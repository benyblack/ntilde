using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;

namespace Ntilde.Mux.Tests.Client;

/// <summary>The client's side of a resync: a Snapshot frame with <see cref="MuxProtocol.ResyncRequestId"/> for a session it follows.</summary>
public sealed class MuxClientResyncTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(MuxClient Client, ClientPaneModel Pane, Guid Id)> AttachedAsync(FakeMuxServerEnd fake, MuxClientOptions? options = null)
    {
        Task<MuxClient> connect = MuxClient.ConnectAsync(fake.ClientEnd, options ?? new MuxClientOptions(), Ct);
        await fake.AcceptHelloAsync();
        MuxClient client = await connect;
        Guid id = Guid.NewGuid();
        var pane = new ClientPaneModel(client.OpenSession(id));
        Task<long> attach = pane.Session.AttachAsync(100, MuxTestHost.DefaultPresentation, Ct);
        MuxRequest request = await fake.ReadRequestAsync();
        fake.Raw.Send(MuxFrames.Snapshot(request.Id, id, 0, FakeMuxServerEnd.SnapshotJson()));
        await attach;
        return (client, pane, id);
    }

    /// <summary>Round trip: the fake answers the ping only after the client has read everything sent before it.</summary>
    private static async Task SettleAsync(FakeMuxServerEnd fake, MuxClient client)
    {
        Task ping = client.PingAsync(Ct);
        MuxRequest request = await fake.ReadRequestAsync();
        fake.Reply(request.Id, new MuxEmpty(), MuxJsonContext.Default.MuxEmpty);
        await ping;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_hello_offers_resync_unless_the_client_opts_out(bool accept)
    {
        using var fake = FakeMuxServerEnd.Create();
        Task<MuxClient> connect = MuxClient.ConnectAsync(fake.ClientEnd, new MuxClientOptions { AcceptResync = accept }, Ct);
        MuxRequest hello = await fake.ReadRequestAsync();
        fake.Reply(hello.Id, new WelcomeResult { Version = 1 }, MuxJsonContext.Default.WelcomeResult);
        using MuxClient client = await connect;

        Assert.Equal(accept, MuxFrames.ParseParams(hello.Params, MuxJsonContext.Default.HelloParams).Resync);
        Assert.Equal(accept, hello.Params!.Value.EnumerateObject().Any(p => string.Equals(p.Name, nameof(HelloParams.Resync), StringComparison.OrdinalIgnoreCase))); // absent when not offered: an older daemon sees the hello it always saw
    }

    [Fact]
    public async Task A_resync_replaces_the_state_and_the_stream_goes_on_from_it()
    {
        using var fake = FakeMuxServerEnd.Create();
        (MuxClient client, ClientPaneModel pane, Guid id) = await AttachedAsync(fake);
        using (client)
        {
            fake.Raw.Send(MuxFrames.Output(id, 0, "old"u8));
            // The daemon sent nothing for offsets 3..99: the snapshot stands in for them.
            fake.Raw.Send(MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, id, 100, FakeMuxServerEnd.SnapshotJson("new screen", streamSeq: 100)));
            fake.Raw.Send(MuxFrames.Output(id, 100, "!"u8));
            await SettleAsync(fake, client);

            Assert.True(client.IsConnected);
            Assert.Equal(["snapshot@0+0", "out:old", "snapshot@100+0", "out:!"], pane.Events);
            Assert.Equal(101, pane.Session.StreamPosition);
            Assert.Equal(0, pane.Session.AttachedSeq); // still the attach's own
            Assert.Equal(1, pane.Session.ResyncCount);
            Assert.Equal("new screen!", Ntilde.Replay.BufferSnapshot.Capture(pane.Buffer).Lines[0].TrimEnd());
        }
    }

    [Fact]
    public async Task A_resync_for_a_session_this_client_no_longer_follows_is_ignored()
    {
        using var fake = FakeMuxServerEnd.Create();
        (MuxClient client, ClientPaneModel pane, Guid id) = await AttachedAsync(fake);
        using (client)
        {
            fake.Raw.Send(MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, Guid.NewGuid(), 5, FakeMuxServerEnd.SnapshotJson("x", streamSeq: 5))); // never opened here
            pane.Session.Detach(userDetached: false);
            using (MuxInboundFrame? detach = await fake.Raw.ReadAsync()) Assert.Equal(MuxFrameKind.Request, detach?.Kind);
            fake.Raw.Send(MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, id, 7, FakeMuxServerEnd.SnapshotJson("y", streamSeq: 7))); // in flight when it detached
            await SettleAsync(fake, client);

            Assert.True(client.IsConnected);
            Assert.Equal(["snapshot@0+0"], pane.Events);
            Assert.Equal(0, pane.Session.ResyncCount);
        }
    }

    [Fact]
    public async Task A_resync_for_a_session_opened_again_but_not_attached_is_dropped_before_it_is_decoded()
    {
        using var fake = FakeMuxServerEnd.Create();
        (MuxClient client, ClientPaneModel pane, Guid id) = await AttachedAsync(fake);
        using (client)
        {
            pane.Session.Detach(userDetached: false);
            using (MuxInboundFrame? detach = await fake.Raw.ReadAsync()) Assert.Equal(MuxFrameKind.Request, detach?.Kind);
            var reopened = new ClientPaneModel(client.OpenSession(id)); // in the table again, following nothing yet

            // In flight when the old pane detached. Nothing adopts it, so even one that could not be adopted is no error.
            fake.Raw.Send(MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, id, 7, "{not a snapshot"u8));
            await SettleAsync(fake, client);

            Assert.True(client.IsConnected);
            Assert.Empty(reopened.Events);
            Assert.Equal(0, reopened.Session.ResyncCount);
        }
    }

    [Fact]
    public async Task A_resync_that_moves_the_stream_back_disconnects_with_protocol_error()
    {
        using var fake = FakeMuxServerEnd.Create();
        (MuxClient client, ClientPaneModel pane, Guid id) = await AttachedAsync(fake);
        using (client)
        {
            fake.Raw.Send(MuxFrames.Output(id, 0, "0123456789"u8));
            fake.Raw.Send(MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, id, 4, FakeMuxServerEnd.SnapshotJson("back", streamSeq: 4)));

            await TestWait.UntilAsync(() => client.DisconnectReason is not null, "the client drops the connection and says why");
            Assert.Equal(MuxErrorCodes.ProtocolError, client.DisconnectReason);
            Assert.Equal(["snapshot@0+0", "out:0123456789"], pane.Events);
        }
    }

    [Fact]
    public async Task A_resync_nobody_offered_to_accept_disconnects_with_protocol_error()
    {
        using var fake = FakeMuxServerEnd.Create();
        (MuxClient client, ClientPaneModel pane, Guid id) = await AttachedAsync(fake, new MuxClientOptions { AcceptResync = false });
        using (client)
        {
            fake.Raw.Send(MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, id, 3, FakeMuxServerEnd.SnapshotJson("x", streamSeq: 3)));

            await TestWait.UntilAsync(() => client.DisconnectReason is not null, "the client drops the connection and says why");
            Assert.Equal(MuxErrorCodes.ProtocolError, client.DisconnectReason);
            Assert.Equal(["snapshot@0+0"], pane.Events);
        }
    }

    [Fact]
    public async Task A_resync_without_parser_state_disconnects_and_touches_no_buffer()
    {
        using var fake = FakeMuxServerEnd.Create();
        (MuxClient client, ClientPaneModel pane, Guid id) = await AttachedAsync(fake);
        using (client)
        {
            // A buffer-only snapshot is a valid attach payload; as a resync it would leave the parser where the skipped output found it.
            Ntilde.VT.TerminalStateSnapshot bufferOnly = new Ntilde.VT.TerminalBuffer(80, 24).ExportState(100);
            bufferOnly.StreamSeq = 3;
            bufferOnly.DecoderTail = [];
            bufferOnly.Parser = null!;
            byte[] json = Ntilde.VT.TerminalStateSerializer.ToBytes(bufferOnly);
            Assert.Null(Ntilde.VT.TerminalStateSerializer.FromBytes(json).Parser); // it arrives as it was sent: no parser state
            fake.Raw.Send(MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, id, 3, json));

            await TestWait.UntilAsync(() => client.DisconnectReason is not null, "the client drops the connection and says why");
            Assert.Equal(MuxErrorCodes.ProtocolError, client.DisconnectReason);
            Assert.Equal(["snapshot@0+0"], pane.Events);
        }
    }

    [Fact]
    public async Task A_malformed_resync_disconnects_and_touches_no_buffer()
    {
        using var fake = FakeMuxServerEnd.Create();
        (MuxClient client, ClientPaneModel pane, Guid id) = await AttachedAsync(fake);
        using (client)
        {
            fake.Raw.Send(MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, id, 3, "{not a snapshot"u8));

            await TestWait.UntilAsync(() => client.DisconnectReason is not null, "the client drops the connection and says why");
            Assert.Equal(MuxErrorCodes.ProtocolError, client.DisconnectReason);
            Assert.Equal(["snapshot@0+0"], pane.Events);
        }
    }
}
