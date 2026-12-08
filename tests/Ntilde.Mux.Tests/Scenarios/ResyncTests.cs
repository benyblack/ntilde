using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;

namespace Ntilde.Mux.Tests.Scenarios;

/// <summary>
/// A client that reads more slowly than a session produces (a window parsing behind its own daemon) is no longer
/// disconnected as <c>client_too_slow</c>: it stays attached, skips ahead by snapshot, and ends with the daemon's
/// screen without anyone acting (Phase 1 spec §7, 2026-12-04). Deterministic: the slow client's delivery thread is
/// held in its output handler, so it reads nothing until the test lets it.
/// </summary>
public sealed class ResyncTests
{
    private const int Budget = 64 * 1024;
    private const int Pipe = 16 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MuxTestHost NewHost() =>
        new(new MuxServerOptions { ClientSendBudgetBytes = Budget, ForceConPtyFiltering = false }, pipeCapacityBytes: Pipe);

    /// <summary>Holds the client's delivery thread inside the session's output handler until the returned gate is set.</summary>
    private static ManualResetEventSlim Stall(ClientPaneModel pane)
    {
        var gate = new ManualResetEventSlim(false);
        pane.Session.OutputBytesReceived += _ => gate.Wait(Ct);
        return gate;
    }

    /// <summary>Coloured log lines, about 100 bytes each: <paramref name="count"/> of them from <paramref name="first"/>.</summary>
    private static void EmitLines(MuxTestHost host, Guid id, int first, int count)
    {
        for (int i = first; i < first + count; i++)
        {
            host.Fake(id).Emit($"\x1b[3{i % 8}m{i:D6}\x1b[0m a line of output that a window parsing more slowly than its daemon falls behind on\r\n");
        }
    }

    [Fact]
    public async Task A_client_that_falls_a_budget_behind_stays_attached_and_ends_with_the_daemons_screen()
    {
        using var host = NewHost();
        string? closed = null;
        host.Server.ConnectionClosed += c => closed = c.CloseReason ?? "closed";
        MuxClient client = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(client);
        ClientPaneModel pane = await MuxTestHost.AttachPaneAsync(client, id);
        using ManualResetEventSlim gate = Stall(pane);

        EmitLines(host, id, 0, 4000); // ~400 KiB against a 64 KiB budget and a 16 KiB pipe
        await host.Mux(id).FlushAsync();

        // The session never waited, the client is still attached, and it is marked as lagging rather than dropped.
        Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());
        Assert.Equal(1, host.Mux(id).AttachedClients);
        Assert.True(client.IsConnected);

        // A request made while the queue is full of output is answered, not read as a slow client.
        Task ping = client.PingAsync(Ct);
        host.Fake(id).Emit("the last line\r\n");
        await host.Mux(id).FlushAsync(); // parsed while the client still lags, so the resync's snapshot includes it
        gate.Set();
        await ping;
        await host.SettleAsync(id, client);

        Assert.Null(closed);
        Assert.True(client.IsConnected);
        Assert.True(pane.Session.IsAttached);
        Assert.Equal(1, pane.Session.ResyncCount);
        Assert.Equal(0, await host.Mux(id).LaggingSubscribersForTestAsync());
        Assert.Equal(1, host.Mux(id).AttachedClients);
        host.AssertPaneMatchesMux(id, pane, "after the resync");
        Assert.Equal(2, pane.Events.Count(e => e.StartsWith("snapshot@", StringComparison.Ordinal)));
        Assert.StartsWith("snapshot@", pane.Events[^1], StringComparison.Ordinal); // nothing was sent after the snapshot: it is the final screen

        // It follows the stream again from there: later output arrives as output, with no further snapshot.
        host.Fake(id).Emit("after the flood\r\n");
        await host.SettleAsync(id, client);
        Assert.Equal("out:after the flood\r\n", pane.Events[^1]);
        Assert.Equal(1, pane.Session.ResyncCount);
        host.AssertPaneMatchesMux(id, pane, "after the flood");
    }

    [Fact]
    public async Task A_client_that_keeps_falling_behind_is_resynchronised_each_time()
    {
        using var host = NewHost();
        MuxClient client = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(client);
        ClientPaneModel pane = await MuxTestHost.AttachPaneAsync(client, id);
        var gate = new ManualResetEventSlim(false);
        pane.Session.OutputBytesReceived += _ => gate.Wait(Ct);
        try
        {
            for (int round = 0; round < 3; round++)
            {
                gate.Reset();
                EmitLines(host, id, round * 4000, 4000);
                await host.Mux(id).FlushAsync();
                Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());
                gate.Set();
                await host.SettleAsync(id, client);
                Assert.Equal(round + 1, pane.Session.ResyncCount);
                host.AssertPaneMatchesMux(id, pane, $"round {round}");
            }

            Assert.True(client.IsConnected);
            Assert.Equal(1, host.Mux(id).AttachedClients);
        }
        finally
        {
            gate.Set();
            gate.Dispose();
        }
    }

    [Fact]
    public async Task Nobody_else_notices_a_lagging_client()
    {
        using var host = NewHost();
        MuxClient slowClient = await host.ConnectClientAsync();
        MuxClient healthy = await host.ConnectClientAsync();
        Guid flooded = await MuxTestHost.SpawnAsync(slowClient);
        Guid quiet = await MuxTestHost.SpawnAsync(slowClient);
        ClientPaneModel slowPane = await MuxTestHost.AttachPaneAsync(slowClient, flooded);
        ClientPaneModel quietPane = await MuxTestHost.AttachPaneAsync(slowClient, quiet); // another pane of the same window
        ClientPaneModel healthyPane = await MuxTestHost.AttachPaneAsync(healthy, flooded);
        using ManualResetEventSlim gate = Stall(slowPane);

        // Paced so the healthy client itself never falls a budget behind; the stalled one's backlog only grows.
        for (int first = 0; first < 4000; first += 200)
        {
            EmitLines(host, flooded, first, 200);
            await host.Mux(flooded).FlushAsync();
            long target = host.Mux(flooded).StreamPosition;
            await TestWait.UntilAsync(() => healthyPane.Session.StreamPosition >= target, "the healthy client caught up", TimeSpan.FromSeconds(30));
        }

        // Several small chunks, as a prompt and what follows it arrive: none is written yet, and none makes the pane lag.
        host.Fake(quiet).Emit("the other pane's ");
        host.Fake(quiet).Emit("output");
        host.Fake(quiet).Emit("\r\n");
        host.Fake(quiet).Emit("$ ");
        await host.Mux(quiet).FlushAsync();
        Assert.Equal(1, await host.Mux(flooded).LaggingSubscribersForTestAsync());
        Assert.Equal(0, await host.Mux(quiet).LaggingSubscribersForTestAsync());
        Assert.Equal(2, host.Mux(flooded).AttachedClients);

        gate.Set();
        await host.SettleAsync(flooded, slowClient, healthy);
        await host.SettleAsync(quiet, slowClient);

        // The healthy client got every byte as output: one snapshot, its attach's.
        Assert.Equal(0, healthyPane.Session.ResyncCount);
        Assert.Equal(1, healthyPane.Events.Count(e => e.StartsWith("snapshot@", StringComparison.Ordinal)));
        host.AssertPaneMatchesMux(flooded, healthyPane, "the healthy client");

        // The slow window's other pane lost nothing either, and the flooded one is back in step.
        Assert.Equal(0, quietPane.Session.ResyncCount);
        Assert.Equal(["snapshot@0+0", "out:the other pane's ", "out:output", "out:\r\n", "out:$ "], quietPane.Events);
        host.AssertPaneMatchesMux(quiet, quietPane, "the slow window's other pane");
        Assert.Equal(1, slowPane.Session.ResyncCount);
        host.AssertPaneMatchesMux(flooded, slowPane, "the slow window's flooded pane");
        Assert.True(slowClient.IsConnected);
    }

    [Fact]
    public async Task A_resize_while_a_client_lags_reaches_it_with_the_resync()
    {
        using var host = NewHost();
        MuxClient slowClient = await host.ConnectClientAsync();
        MuxClient other = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(slowClient);
        ClientPaneModel slowPane = await MuxTestHost.AttachPaneAsync(slowClient, id);
        ClientPaneModel otherPane = await MuxTestHost.AttachPaneAsync(other, id, maxScrollbackRows: 0);
        using ManualResetEventSlim gate = Stall(slowPane);

        for (int first = 0; first < 2000; first += 200)
        {
            EmitLines(host, id, first, 200);
            await host.Mux(id).FlushAsync();
            long target = host.Mux(id).StreamPosition;
            await TestWait.UntilAsync(() => otherPane.Session.StreamPosition >= target, "the other client caught up", TimeSpan.FromSeconds(30));
        }

        Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());
        otherPane.Session.Resize(100, 30);
        await host.SettleAsync(id, other);
        host.Fake(id).Emit("written at the new size\r\n");
        await host.SettleAsync(id, other);

        gate.Set();
        await host.SettleAsync(id, slowClient, other);

        Assert.True(slowClient.IsConnected); // a resize event at an offset its stream never reached would have been a protocol error
        Assert.DoesNotContain(slowPane.Events, e => e.StartsWith("resize:", StringComparison.Ordinal));
        Assert.Equal((100, 30), (slowPane.Buffer.Cols, slowPane.Buffer.Rows));
        Assert.Equal(1, slowPane.Session.ResyncCount);
        host.AssertPaneMatchesMux(id, slowPane, "the lagging client after the resize");
        Assert.Contains("resize:100x30", otherPane.Events);
    }

    [Fact]
    public async Task A_session_that_exits_while_a_client_lags_shows_its_final_screen_and_then_its_exit()
    {
        using var host = NewHost();
        MuxClient client = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(client);
        ClientPaneModel pane = await MuxTestHost.AttachPaneAsync(client, id);
        var order = new List<string>();
        pane.Session.SnapshotReceived += _ => { lock (order) order.Add("snapshot"); };
        pane.Session.OnExit += code => { lock (order) order.Add($"exit:{code}"); };
        using ManualResetEventSlim gate = Stall(pane);

        EmitLines(host, id, 0, 4000);
        host.Fake(id).Emit("the shell's last words\r\n");
        host.Fake(id).Exit(3);
        await host.Mux(id).FlushAsync();
        Assert.Equal(0, await host.Mux(id).LaggingSubscribersForTestAsync()); // the exit did not wait for the client

        gate.Set();
        await TestWait.UntilAsync(() => !pane.Session.IsProcessRunning, "the exit arrived");
        await host.SettleAsync(id, client);

        lock (order) Assert.Equal(["snapshot", "exit:3"], order);
        Assert.Equal(1, pane.Session.ResyncCount);
        host.AssertPaneMatchesMux(id, pane, "the final screen");
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Two_panes_that_catch_up_together_are_both_resynchronised_whatever_the_snapshot_budget()
    {
        // One resync snapshot is always taken; a second beside it has to fit this bound, and here never does. An
        // attach's snapshot that does not fit its account ends the client; a resync's waits its turn instead.
        using var host = new MuxTestHost(
            new MuxServerOptions { ClientSendBudgetBytes = Budget, MaxQueuedSnapshotBytes = 1024, ForceConPtyFiltering = false }, pipeCapacityBytes: Pipe);
        string? closed = null;
        host.Server.ConnectionClosed += c => closed = c.CloseReason ?? "closed";
        MuxClient client = await host.ConnectClientAsync();
        Guid first = await MuxTestHost.SpawnAsync(client);
        Guid second = await MuxTestHost.SpawnAsync(client);
        ClientPaneModel firstPane = await MuxTestHost.AttachPaneAsync(client, first);
        await client.PingAsync(Ct); // the pong is written after the first snapshot's charge is refunded: the second attach's must not meet it
        ClientPaneModel secondPane = await MuxTestHost.AttachPaneAsync(client, second);
        using var gate = new ManualResetEventSlim(false);
        firstPane.Session.OutputBytesReceived += _ => gate.Wait(Ct);
        secondPane.Session.OutputBytesReceived += _ => gate.Wait(Ct);

        EmitLines(host, first, 0, 4000);
        EmitLines(host, second, 0, 4000);
        await host.Mux(first).FlushAsync();
        await host.Mux(second).FlushAsync();
        Assert.Equal(1, await host.Mux(first).LaggingSubscribersForTestAsync());
        Assert.Equal(1, await host.Mux(second).LaggingSubscribersForTestAsync());

        gate.Set();
        await TestWait.UntilAsync(() => firstPane.Session.ResyncCount > 0 && secondPane.Session.ResyncCount > 0, "both panes were resynchronised", TimeSpan.FromSeconds(30));
        await host.SettleAsync(first, client);
        await host.SettleAsync(second, client);

        Assert.Null(closed);
        Assert.True(client.IsConnected);
        host.AssertPaneMatchesMux(first, firstPane, "the first pane");
        host.AssertPaneMatchesMux(second, secondPane, "the second pane");
    }

    [Fact]
    public async Task A_lagging_client_whose_connection_stops_moving_is_dropped_and_its_exited_session_reaped()
    {
        using var host = new MuxTestHost(
            new MuxServerOptions { ClientSendBudgetBytes = Budget, LaggingClientStallTimeout = StallTimeout, ForceConPtyFiltering = false },
            pipeCapacityBytes: Pipe);
        var closed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        MuxClient idle = await host.ConnectClientAsync(); // attached to nothing, never waited on
        Guid id = await MuxTestHost.SpawnAsync(idle);
        MuxClient client = await host.ConnectClientAsync();
        ClientPaneModel pane = await MuxTestHost.AttachPaneAsync(client, id);
        using ManualResetEventSlim gate = Stall(pane);
        try
        {
            host.Server.ConnectionClosed += c => closed.TrySetResult(c.CloseReason);
            EmitLines(host, id, 0, 4000);
            host.Fake(id).Exit(0); // the shell ends while the client that stopped reading is still attached
            await host.Mux(id).FlushAsync();
            Assert.Equal(1, host.Mux(id).AttachedClients);
            Assert.Equal(0, host.Server.ReapExitedSessions(TimeSpan.Zero)); // pinned by the attached client

            // Checks before the deadline observe nothing, however many. Past it, the first only notes the standstill (a
            // reader that resumes has until the next one), and the second, at the same standstill, drops.
            Assert.Equal(0, host.Server.DropStalledClients());
            Assert.Equal(0, host.Server.DropStalledClients());
            long later = PastTheStallTimeout();
            Assert.Equal(0, host.Server.DropStalledClients(later));
            Assert.False(closed.Task.IsCompleted);
            Assert.Equal(1, host.Server.DropStalledClients(later));

            Assert.Equal(MuxErrorCodes.ClientTooSlow, await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            await TestWait.UntilAsync(() => host.Mux(id).AttachedClients == 0, "the dropped client's subscription is gone");
            Assert.Equal(1, host.Server.ReapExitedSessions(TimeSpan.Zero));
            Assert.True(idle.IsConnected); // idle for as long, but nobody waited on it
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task The_exit_that_resynchronises_a_waited_client_does_not_restart_its_stall_clock()
    {
        using var host = new MuxTestHost(
            new MuxServerOptions { ClientSendBudgetBytes = Budget, LaggingClientStallTimeout = StallTimeout, ForceConPtyFiltering = false },
            pipeCapacityBytes: Pipe);
        MuxClient idle = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(idle);
        MuxClient client = await host.ConnectClientAsync();
        ClientPaneModel pane = await MuxTestHost.AttachPaneAsync(client, id);
        using ManualResetEventSlim gate = Stall(pane);
        try
        {
            EmitLines(host, id, 0, 4000);
            await host.Mux(id).FlushAsync();
            Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());

            // The wait has begun: the one connection a session waits on says when.
            MuxServerConnection waitedOn = Assert.Single(host.Server.ConnectionsForTest, connection => connection.WaitingSinceTicksForTest is not null);
            long began = waitedOn.WaitingSinceTicksForTest!.Value;

            // The shell ends at a later tick. Its exit resynchronises the subscriber at once, before the catch-up
            // callback of that wait has come: the snapshot takes the wait's place, it does not begin a new one. Read
            // from the connection's own record of the wait, so nothing here depends on when its sender last wrote.
            await ClockAdvancesAsync();
            host.Fake(id).Exit(0);
            await host.Mux(id).FlushAsync();
            Assert.Equal(0, await host.Mux(id).LaggingSubscribersForTestAsync());
            Assert.Equal(began, waitedOn.WaitingSinceTicksForTest); // still waited on, since the same tick

            // And the stalled client is dropped on that clock, as before the exit.
            long later = PastTheStallTimeout();
            Assert.Equal(0, host.Server.DropStalledClients(later)); // noted
            Assert.Equal(1, host.Server.DropStalledClients(later)); // dropped
            Assert.True(idle.IsConnected);
        }
        finally
        {
            gate.Set();
        }
    }

    /// <summary>Returns once <see cref="Environment.TickCount64"/> has moved on by more than its coarsest resolution.</summary>
    private static Task ClockAdvancesAsync()
    {
        long from = Environment.TickCount64;
        return TestWait.UntilAsync(() => Environment.TickCount64 >= from + 50, "the clock advanced");
    }

    /// <summary>Long enough that no real pause in a test reaches it: the stall tests move the clock instead (<see cref="PastTheStallTimeout"/>).</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromHours(1);

    private static long PastTheStallTimeout() => Environment.TickCount64 + (2 * (long)StallTimeout.TotalMilliseconds);

    /// <summary>A hand-driven client that offered resync, attached to <paramref name="id"/> with its attach snapshot already read.</summary>
    private static async Task<RawMuxConnection> AttachRawResyncClientAsync(MuxTestHost host, Guid id)
    {
        RawMuxConnection raw = host.ConnectRaw();
        raw.Request(MuxMethods.Hello, new HelloParams { MinVersion = 1, MaxVersion = 1, ClientKind = "raw", Resync = true }, MuxJsonContext.Default.HelloParams);
        Assert.Null((await raw.ReadResponseAsync()).Error);
        raw.Request(MuxMethods.Attach, new AttachParams { SessionId = id, MaxScrollbackRows = 10_000, Presentation = MuxTestHost.DefaultPresentation },
            MuxJsonContext.Default.AttachParams);
        using (MuxInboundFrame? snapshot = await raw.ReadAsync()) Assert.Equal(MuxFrameKind.Snapshot, snapshot?.Kind);
        return raw;
    }

    [Fact]
    public async Task A_client_that_stops_reading_inside_its_resync_snapshot_is_still_dropped()
    {
        using var host = new MuxTestHost(
            new MuxServerOptions { ClientSendBudgetBytes = Budget, LaggingClientStallTimeout = StallTimeout, ForceConPtyFiltering = false },
            pipeCapacityBytes: Pipe);
        var closed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        MuxClient healthy = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(healthy);
        RawMuxConnection raw = await AttachRawResyncClientAsync(host, id);
        host.Server.ConnectionClosed += c => closed.TrySetResult(c.CloseReason);

        EmitLines(host, id, 0, 4000); // far more scrollback than the pipe holds: the resync snapshot cannot be written unread
        await host.Mux(id).FlushAsync();
        Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());

        // Read the whole backlog and then only the header of the snapshot that follows it: the server's sender is now
        // blocked inside the resync snapshot, with no catch-up wait left to stand for it.
        byte[] header = new byte[MuxProtocol.FrameHeaderBytes];
        while (true)
        {
            await raw.Stream.ReadExactlyAsync(header, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            (MuxFrameKind kind, int length) = MuxFrameCodec.ReadHeader(header, MuxProtocol.MaxFrameBytes);
            if (kind == MuxFrameKind.Snapshot)
            {
                Assert.True(length > Pipe, "the snapshot must not fit the pipe, or it would be written in full");
                break;
            }

            await raw.Stream.ReadExactlyAsync(new byte[length], Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        Assert.Equal(0, await host.Mux(id).LaggingSubscribersForTestAsync()); // the session has done its part
        Assert.Equal(1, host.Mux(id).AttachedClients);
        long later = PastTheStallTimeout();
        Assert.Equal(0, host.Server.DropStalledClients(later)); // noted
        Assert.Equal(1, host.Server.DropStalledClients(later)); // and dropped: the snapshot still in flight is what is waited for
        Assert.Equal(MuxErrorCodes.ClientTooSlow, await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await TestWait.UntilAsync(() => host.Mux(id).AttachedClients == 0, "its subscription is gone");
    }

    [Fact]
    public async Task A_pane_that_detaches_while_lagging_does_not_leave_its_connection_open_to_the_stall_check()
    {
        using var host = new MuxTestHost(
            new MuxServerOptions { ClientSendBudgetBytes = Budget, LaggingClientStallTimeout = StallTimeout, ForceConPtyFiltering = false },
            pipeCapacityBytes: Pipe);
        string? closed = null;
        MuxClient healthy = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(healthy);
        RawMuxConnection raw = await AttachRawResyncClientAsync(host, id);
        host.Server.ConnectionClosed += c => closed = c.CloseReason ?? "closed";

        EmitLines(host, id, 0, 4000);
        await host.Mux(id).FlushAsync();
        Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());

        // The window closes that pane (its other panes stay on the connection) and then reads nothing for a long time.
        raw.Request(MuxMethods.Detach, new DetachParams { SessionId = id }, MuxJsonContext.Default.DetachParams);
        await TestWait.UntilAsync(() => host.Mux(id).AttachedClients == 0, "the detach was handled");
        Assert.Equal(0, await host.Mux(id).LaggingSubscribersForTestAsync());

        long later = PastTheStallTimeout();
        Assert.Equal(0, host.Server.DropStalledClients(later));
        Assert.Equal(0, host.Server.DropStalledClients(later)); // nobody waits on it: not dropped, however long it stands still
        Assert.Null(closed);
    }

    [Fact]
    public async Task A_pane_that_detaches_while_its_resync_snapshot_is_being_written_is_no_longer_waited_for()
    {
        using var host = new MuxTestHost(
            new MuxServerOptions { ClientSendBudgetBytes = Budget, LaggingClientStallTimeout = StallTimeout, ForceConPtyFiltering = false },
            pipeCapacityBytes: Pipe);
        string? closed = null;
        MuxClient healthy = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(healthy);
        RawMuxConnection raw = await AttachRawResyncClientAsync(host, id);
        host.Server.ConnectionClosed += c => closed = c.CloseReason ?? "closed";

        EmitLines(host, id, 0, 4000);
        await host.Mux(id).FlushAsync();
        Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());

        // Read the backlog and the header of the resync snapshot only: the snapshot is in flight, and stays so.
        byte[] header = new byte[MuxProtocol.FrameHeaderBytes];
        while (true)
        {
            await raw.Stream.ReadExactlyAsync(header, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            (MuxFrameKind kind, int length) = MuxFrameCodec.ReadHeader(header, MuxProtocol.MaxFrameBytes);
            if (kind == MuxFrameKind.Snapshot) break;
            await raw.Stream.ReadExactlyAsync(new byte[length], Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        Assert.Equal(0, await host.Mux(id).LaggingSubscribersForTestAsync());

        // The window closes that pane now. Its other panes share the connection, and must not be dropped for a
        // snapshot nobody is waiting for.
        raw.Request(MuxMethods.Detach, new DetachParams { SessionId = id }, MuxJsonContext.Default.DetachParams);
        await TestWait.UntilAsync(() => host.Mux(id).AttachedClients == 0, "the detach was handled");
        await host.Mux(id).LaggingSubscribersForTestAsync(); // a control item behind the detach: its cancellation has run

        long later = PastTheStallTimeout();
        Assert.Equal(0, host.Server.DropStalledClients(later));
        Assert.Equal(0, host.Server.DropStalledClients(later));
        Assert.Null(closed);
    }

    [Fact]
    public async Task The_stall_timeout_counts_from_the_start_of_the_wait_not_from_an_idle_connections_last_write()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(1);
        using var host = new MuxTestHost(
            new MuxServerOptions { ClientSendBudgetBytes = Budget, LaggingClientStallTimeout = timeout, ForceConPtyFiltering = false },
            pipeCapacityBytes: Pipe);
        MuxClient healthy = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(healthy);
        RawMuxConnection raw = await AttachRawResyncClientAsync(host, id);
        _ = raw;

        await Task.Delay(timeout + TimeSpan.FromMilliseconds(200), Ct); // idle for longer than the timeout: its last write is old

        // The first frame of the burst is bigger than the pipe, so the write blocks at once and stamps no progress; the
        // second does not fit the budget beside it, and the wait begins.
        byte[] chunk = new byte[60 * 1024];
        Array.Fill(chunk, (byte)'x');
        host.Fake(id).Emit(chunk);
        host.Fake(id).Emit(chunk);
        await host.Mux(id).FlushAsync();
        Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());

        // Two checks straight away, as two daemon ticks would be: the wait is milliseconds old, whatever the connection did before.
        Assert.Equal(0, host.Server.DropStalledClients());
        Assert.Equal(0, host.Server.DropStalledClients());
        Assert.Equal(1, host.Mux(id).AttachedClients);

        // ... and a full timeout of standing still does drop it.
        long later = Environment.TickCount64 + (2 * (long)timeout.TotalMilliseconds);
        Assert.Equal(0, host.Server.DropStalledClients(later));
        Assert.Equal(1, host.Server.DropStalledClients(later));
    }

    [Fact]
    public async Task A_client_nobody_waits_on_is_never_dropped_for_standing_still()
    {
        using var host = new MuxTestHost(
            new MuxServerOptions { ClientSendBudgetBytes = Budget, LaggingClientStallTimeout = TimeSpan.FromMilliseconds(1), ForceConPtyFiltering = false },
            pipeCapacityBytes: Pipe);
        MuxClient client = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(client);
        ClientPaneModel pane = await MuxTestHost.AttachPaneAsync(client, id);
        host.Fake(id).Emit("quiet\r\n");
        await host.SettleAsync(id, client);

        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(0, host.Server.DropStalledClients());
            await Task.Delay(20, Ct);
        }

        Assert.True(client.IsConnected);
        host.AssertPaneMatchesMux(id, pane, "an idle client");
    }

    [Fact]
    public async Task A_lagging_client_that_goes_away_leaves_nothing_behind()
    {
        using var host = NewHost();
        MuxClient healthy = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(healthy);
        MuxClient client = await host.ConnectClientAsync();
        ClientPaneModel pane = await MuxTestHost.AttachPaneAsync(client, id);
        using ManualResetEventSlim gate = Stall(pane);
        try
        {
            EmitLines(host, id, 0, 4000);
            await host.Mux(id).FlushAsync();
            Assert.Equal(1, await host.Mux(id).LaggingSubscribersForTestAsync());

            client.Dispose(); // the window quit mid-flood
            await TestWait.UntilAsync(() => host.Mux(id).AttachedClients == 0, "the departed client's subscription is gone");
            Assert.Equal(0, await host.Mux(id).LaggingSubscribersForTestAsync());

            // The session carries on, and a new client attaches to it as usual.
            host.Fake(id).Emit("still running\r\n");
            ClientPaneModel again = await MuxTestHost.AttachPaneAsync(healthy, id);
            await host.SettleAsync(id, healthy);
            host.AssertPaneMatchesMux(id, again, "a later attach");
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task A_client_that_offers_no_resync_is_disconnected_as_too_slow_as_before()
    {
        using var host = NewHost();
        var closed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        MuxClient healthy = await host.ConnectClientAsync();
        Guid id = await MuxTestHost.SpawnAsync(healthy);
        MuxClient legacy = await host.ConnectClientAsync(new MuxClientOptions { AcceptResync = false });
        host.Server.ConnectionClosed += c => closed.TrySetResult(c.CloseReason);
        ClientPaneModel pane = await MuxTestHost.AttachPaneAsync(legacy, id);
        using ManualResetEventSlim gate = Stall(pane);
        try
        {
            EmitLines(host, id, 0, 4000);
            await host.Mux(id).FlushAsync();

            Assert.Equal(MuxErrorCodes.ClientTooSlow, await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal(0, await host.Mux(id).LaggingSubscribersForTestAsync());
            await TestWait.UntilAsync(() => host.Mux(id).AttachedClients == 0, "the dropped client's subscription is gone");
        }
        finally
        {
            gate.Set();
        }
    }
}
