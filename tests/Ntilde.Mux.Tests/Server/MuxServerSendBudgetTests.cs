using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;
using Ntilde.Mux.Transport;

namespace Ntilde.Mux.Tests.Server;

public sealed class MuxServerSendBudgetTests
{
    [Fact]
    public async Task Overflowing_the_budget_disconnects_as_client_too_slow_without_blocking_the_caller()
    {
        using var server = new MuxServer(new ScriptedSessionFactory(), new MuxServerOptions { ClientSendBudgetBytes = 64 * 1024 });
        (Stream clientEnd, Stream serverEnd) = InMemoryDuplexPipe.Create(4096); // the client never reads
        using var _ = clientEnd;
        var connection = new MuxServerConnection(server, serverEnd);
        connection.Start();

        int accepted = 0;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (accepted < 1000)
        {
            MuxOutboundFrame frame = MuxFrames.Output(Guid.NewGuid(), 0, new byte[1024]);
            bool ok = connection.TryEnqueue(frame);
            frame.Release();
            if (!ok) break;
            accepted++;
        }

        Assert.InRange(accepted, 60, 80); // 64 KiB budget + what fits in the 4 KiB pipe
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), "TryEnqueue must never block");
        await TestWait.UntilAsync(() => connection.CloseReason is not null, "the connection is closed");
        Assert.Equal(MuxErrorCodes.ClientTooSlow, connection.CloseReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_transfer_that_does_not_fit_makes_a_resync_client_lag_and_ends_any_other(bool resync)
    {
        // A t=f file goes ahead of the output frame it belongs to, on the snapshot account. A client that can be
        // resynchronised must not lose its connection (every pane on it) because one pane's files outran it.
        using var server = new MuxServer(new ScriptedSessionFactory(), new MuxServerOptions { MaxQueuedSnapshotBytes = 8 * 1024 });
        (Stream clientEnd, Stream serverEnd) = InMemoryDuplexPipe.Create(4096);
        using var raw = new RawMuxConnection(clientEnd);
        var connection = new MuxServerConnection(server, serverEnd);
        connection.Start();
        raw.Request(MuxMethods.Hello, new HelloParams { MinVersion = 1, MaxVersion = 1, ClientKind = "raw", Resync = resync }, MuxJsonContext.Default.HelloParams);
        Assert.Null((await raw.ReadResponseAsync()).Error);
        // ... and now the client reads nothing more.

        Guid session = Guid.NewGuid();
        var observer = new NullLagObserver();
        MuxOutboundFrame first = MuxFrames.FileTransfer(session, 0, "/tmp/a", new byte[6 * 1024], hasData: true);
        MuxOutboundFrame second = MuxFrames.FileTransfer(session, 0, "/tmp/b", new byte[6 * 1024], hasData: true);
        try
        {
            Assert.Equal(MuxOfferResult.Accepted, connection.OfferOutput(first, observer, 1)); // the account is empty
            MuxOfferResult result = connection.OfferOutput(second, observer, 2);               // 12 KiB against 8 KiB

            if (resync)
            {
                Assert.Equal(MuxOfferResult.Lagging, result);
                Assert.Null(connection.CloseReason);
                Assert.True(connection.TryEnqueue(MuxFrames.Response(new MuxResponse { Id = 9 }))); // a reply still fits its own account
            }
            else
            {
                Assert.Equal(MuxOfferResult.Refused, result);
                await TestWait.UntilAsync(() => connection.CloseReason is not null, "the connection is closed");
                Assert.Equal(MuxErrorCodes.ClientTooSlow, connection.CloseReason);
            }
        }
        finally
        {
            first.Release();
            second.Release();
            connection.Abort("test over");
        }
    }

    [Fact]
    public async Task The_last_snapshot_of_an_ending_session_is_taken_over_the_bound_and_never_ends_the_connection()
    {
        using var server = new MuxServer(new ScriptedSessionFactory(), new MuxServerOptions { MaxQueuedSnapshotBytes = 1024 });
        (Stream clientEnd, Stream serverEnd) = InMemoryDuplexPipe.Create(4096);
        using var raw = new RawMuxConnection(clientEnd);
        var connection = new MuxServerConnection(server, serverEnd);
        connection.Start();
        raw.Request(MuxMethods.Hello, new HelloParams { MinVersion = 1, MaxVersion = 1, ClientKind = "raw", Resync = true }, MuxJsonContext.Default.HelloParams);
        Assert.Null((await raw.ReadResponseAsync()).Error);
        var observer = new NullLagObserver();
        MuxOutboundFrame attach = MuxFrames.Snapshot(7, Guid.NewGuid(), 0, new byte[8 * 1024]);
        MuxOutboundFrame first = MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, Guid.NewGuid(), 0, new byte[8 * 1024]);
        MuxOutboundFrame second = MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, Guid.NewGuid(), 0, new byte[8 * 1024]);
        MuxOutboundFrame last = MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, Guid.NewGuid(), 0, new byte[8 * 1024]);
        try
        {
            Assert.True(connection.TryEnqueue(attach));                                                  // another pane's attach, unread
            Assert.Equal(MuxOfferResult.Accepted, connection.OfferResync(first, observer, 1));          // the resync account is empty
            Assert.Equal(MuxOfferResult.Lagging, connection.OfferResync(second, observer, 2));          // a second waits its turn
            Assert.Equal(MuxOfferResult.Accepted, connection.OfferResync(last, observer, 3, final: true)); // a killed session's cannot

            Assert.Null(connection.CloseReason); // neither account's bound was a reason to drop the window's other panes
        }
        finally
        {
            attach.Release();
            first.Release();
            second.Release();
            last.Release();
            connection.Abort("test over");
        }
    }

    [Fact]
    public async Task The_share_each_quiet_session_gets_stops_at_twice_the_budget_for_the_connection()
    {
        const int budget = 64 * 1024;
        using var server = new MuxServer(new ScriptedSessionFactory(), new MuxServerOptions { ClientSendBudgetBytes = budget });
        (Stream clientEnd, Stream serverEnd) = InMemoryDuplexPipe.Create(4096);
        using var raw = new RawMuxConnection(clientEnd);
        var connection = new MuxServerConnection(server, serverEnd);
        connection.Start();
        raw.Request(MuxMethods.Hello, new HelloParams { MinVersion = 1, MaxVersion = 1, ClientKind = "raw", Resync = true }, MuxJsonContext.Default.HelloParams);
        Assert.Null((await raw.ReadResponseAsync()).Error);
        var observer = new NullLagObserver();
        try
        {
            // One pane floods until it lags; then pane after pane sends a little (within its share of budget / 16 = 4 KiB).
            Guid flooding = Guid.NewGuid();
            while (Offer(connection, flooding, 8 * 1024, observer) == MuxOfferResult.Accepted) { }

            int taken = 0, lagging = 0;
            for (int pane = 0; pane < 200; pane++)
            {
                if (Offer(connection, Guid.NewGuid(), 3 * 1024, observer) == MuxOfferResult.Accepted) taken++;
                else lagging++;
            }

            Assert.True(taken > 0, "a quiet pane is taken although the account is full");
            Assert.True(lagging > 0, "but not without end: a window with many panes is bounded too");
            Assert.InRange(connection.QueuedBytesForTest.Stream, budget, 2 * budget); // the frame that would cross it is not taken
            Assert.Null(connection.CloseReason);
        }
        finally
        {
            connection.Abort("test over");
        }
    }

    private static MuxOfferResult Offer(MuxServerConnection connection, Guid session, int bytes, IMuxLagObserver observer)
    {
        MuxOutboundFrame frame = MuxFrames.Output(session, 0, new byte[bytes]);
        try { return connection.OfferOutput(frame, observer, 1); }
        finally { frame.Release(); }
    }

    private sealed class NullLagObserver : IMuxLagObserver
    {
        public void OnCaughtUp(IMuxFrameSink sink, long token)
        {
        }
    }

    [Fact]
    public void One_frame_larger_than_the_budget_is_accepted_when_nothing_is_queued()
    {
        using var server = new MuxServer(new ScriptedSessionFactory(), new MuxServerOptions { ClientSendBudgetBytes = 1024 });
        (Stream clientEnd, Stream serverEnd) = InMemoryDuplexPipe.Create(4096);
        using var _ = clientEnd;
        var connection = new MuxServerConnection(server, serverEnd);
        connection.Start();

        MuxOutboundFrame big = MuxFrames.Output(Guid.NewGuid(), 0, new byte[10 * 1024]);
        MuxOutboundFrame second = MuxFrames.Output(Guid.NewGuid(), 0, new byte[10 * 1024]);
        try
        {
            Assert.True(connection.TryEnqueue(big));     // a snapshot on a fresh attach
            Assert.False(connection.TryEnqueue(second)); // the first is still in flight: over budget
        }
        finally
        {
            big.Release();
            second.Release();
        }
    }

    [Fact]
    public async Task A_snapshot_is_not_charged_to_the_stream_budget()
    {
        using var server = new MuxServer(new ScriptedSessionFactory(), new MuxServerOptions { ClientSendBudgetBytes = 16 * 1024 });
        (Stream clientEnd, Stream serverEnd) = InMemoryDuplexPipe.Create(4096); // not read until the end
        using var _ = clientEnd;
        var connection = new MuxServerConnection(server, serverEnd);
        connection.Start();

        var frames = new List<MuxOutboundFrame>();
        try
        {
            for (int i = 0; i < 12; i++) frames.Add(MuxFrames.Output(Guid.NewGuid(), 0, new byte[1024]));
            frames.Add(MuxFrames.Snapshot(1, Guid.NewGuid(), 0, new byte[64 * 1024])); // 4x the whole budget
            frames.Add(MuxFrames.Output(Guid.NewGuid(), 0, new byte[1024]));           // stream frames still fit after it

            foreach (MuxOutboundFrame f in frames) Assert.True(connection.TryEnqueue(f), $"{f.Kind} refused");
        }
        finally
        {
            foreach (MuxOutboundFrame f in frames) f.Release();
        }

        // Everything arrives, in order, and the connection is still up.
        int outputs = 0, snapshots = 0;
        while (outputs + snapshots < 14)
        {
            using MuxInboundFrame frame = (await Task.Run(() => MuxFrameReader.Read(clientEnd), TestContext.Current.CancellationToken))!;
            if (frame.Kind == MuxFrameKind.Snapshot) { Assert.Equal(12, outputs); snapshots++; }
            else outputs++;
        }

        Assert.Equal((13, 1), (outputs, snapshots));
        Assert.Null(connection.CloseReason);
    }

    [Fact]
    public void Queued_snapshots_are_bounded_by_MaxQueuedSnapshotBytes()
    {
        using var server = new MuxServer(new ScriptedSessionFactory(), new MuxServerOptions { MaxQueuedSnapshotBytes = 100 * 1024 });
        (Stream clientEnd, Stream serverEnd) = InMemoryDuplexPipe.Create(4096); // the client never reads
        using var _ = clientEnd;
        var connection = new MuxServerConnection(server, serverEnd);
        connection.Start();

        MuxOutboundFrame first = MuxFrames.Snapshot(1, Guid.NewGuid(), 0, new byte[150 * 1024]); // alone: over the bound, still taken
        MuxOutboundFrame second = MuxFrames.Snapshot(2, Guid.NewGuid(), 0, new byte[10 * 1024]);
        try
        {
            Assert.True(connection.TryEnqueue(first));
            Assert.False(connection.TryEnqueue(second)); // the first is still queued or in flight
        }
        finally
        {
            first.Release();
            second.Release();
        }

        Assert.Equal(MuxErrorCodes.ClientTooSlow, connection.CloseReason);
    }
}
