using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;
using Ntilde.Pty;

namespace Ntilde.Mux.Tests.Headless;

/// <summary>
/// A subscriber with no room for output that can be resynchronised (<see cref="MuxOfferResult.Lagging"/>) stays
/// subscribed, gets nothing that sits at a stream position while it lags, and is brought back in step by a snapshot
/// (Phase 1 spec §7, 2026-12-04).
/// </summary>
public sealed class HeadlessResyncTests
{
    private static readonly MuxPresentation Presentation80x24 = new() { Cols = 80, Rows = 24, CellWidthPx = 10, CellHeightPx = 20 };

    private static (HeadlessTerminalSession Mux, ScriptedTerminalSession Fake) NewSession()
    {
        var fake = new ScriptedTerminalSession(new TerminalSessionRequest("scripted", string.Empty, string.Empty, 80, 24, null, false, null));
        var mux = new HeadlessTerminalSession(Guid.NewGuid(), fake, new HeadlessSessionOptions
        {
            Command = "scripted",
            Title = "t",
            Cols = 80,
            Rows = 24,
            ForceConPtyFiltering = false,
        });
        return (mux, fake);
    }

    [Fact]
    public async Task A_lagging_subscriber_gets_no_stream_frames_and_then_a_snapshot_of_where_the_session_is()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            var slow = new LaggingFrameSink();
            var other = new RecordingFrameSink();
            mux.PostAttach(slow, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            mux.PostAttach(other, 2, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            fake.Emit("ab");
            await mux.FlushAsync();

            slow.Lag = true;
            fake.Emit("cd");   // refused: the lag starts at offset 2
            fake.Emit("ef");   // not offered at all
            await mux.FlushAsync();
            mux.PostResize(40, 10, presentation: null); // a resize event sits at an offset the slow stream never reaches
            await mux.InvokeAsync(() => 0);
            fake.Emit("gh");
            await mux.FlushAsync();

            Assert.Equal(["Snapshot@0", "Output@0:ab"], slow.Recorded.Described);
            Assert.Equal(["Snapshot@0", "Output@0:ab", "Output@2:cd", "Output@4:ef", "Resize@6:40x10", "Output@6:gh"], other.Described);
            Assert.Single(slow.LagTokens);
            Assert.Equal(1, await mux.LaggingSubscribersForTestAsync());
            Assert.Equal(2, mux.AttachedClients); // lagging is still attached

            slow.Lag = false;
            slow.CatchUp();
            await mux.InvokeAsync(() => 0);
            fake.Emit("ij");
            await mux.FlushAsync();

            Assert.Equal(["Snapshot@0", "Output@0:ab", "Snapshot@8", "Output@8:ij"], slow.Recorded.Described);
            Assert.Equal([(1L, 0L), (MuxProtocol.ResyncRequestId, 8L)], slow.Snapshots);
            Assert.Equal(0, await mux.LaggingSubscribersForTestAsync());
            Assert.False(slow.DroppedAsTooSlow);
            Assert.Equal(2, mux.AttachedClients);
            Assert.Equal((40, 10), (mux.Cols, mux.Rows)); // the resync resized nothing: the snapshot carries the size
        }
    }

    [Fact]
    public async Task A_resync_snapshot_restores_to_the_sessions_own_state()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            var slow = new LaggingFrameSink { Lag = true };
            mux.PostAttach(slow, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            for (int i = 0; i < 60; i++) fake.Emit($"\x1b[3{i % 8}mline {i}\x1b[0m\r\n");
            fake.Emit([0xE2, 0x82]); // ends inside a code point: the snapshot carries the tail
            await mux.FlushAsync();
            slow.CatchUp(0);
            await mux.InvokeAsync(() => 0);

            RecordedFrame resync = slow.Recorded.Frames.Last(f => f.Kind == MuxFrameKind.Snapshot);
            Assert.True(MuxFrames.TryParseSnapshot(resync.Payload, out long requestId, out Guid id, out long seq, out ReadOnlySpan<byte> json));
            Assert.Equal(MuxProtocol.ResyncRequestId, requestId);
            Assert.Equal(mux.Id, id);
            Ntilde.VT.TerminalStateSnapshot snapshot = Ntilde.VT.TerminalStateSerializer.FromBytes(json);
            Assert.Equal(seq, snapshot.StreamSeq);
            byte[] tail = Assert.IsType<byte[]>(snapshot.DecoderTail);
            Assert.Equal(mux.StreamPosition, snapshot.StreamSeq + tail.Length);
            Assert.Equal(2, tail.Length);

            var buffer = new Ntilde.VT.TerminalBuffer(80, 24);
            var parser = new Ntilde.VT.AnsiParser(buffer, forceConPtyFiltering: false) { ImageDecoder = null, RetainSixelSources = true, AllowNonSixelImages = false, AllowNativeKittyGraphics = false };
            Ntilde.VT.TerminalStateTransfer.Restore(buffer, parser, snapshot);
            await mux.InvokeAsync(() =>
            {
                Ntilde.VT.Tests.StateTransfer.TerminalStateAssert.AssertEquivalent("[resync]", mux.Buffer, mux.Parser, buffer, parser);
                return 0;
            });
        }
    }

    [Fact]
    public async Task A_callback_for_a_lag_that_is_over_does_nothing()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            var slow = new LaggingFrameSink { Lag = true };
            mux.PostAttach(slow, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            fake.Emit("ab");
            await mux.FlushAsync();
            long token = Assert.Single(slow.LagTokens);

            slow.CatchUpWithToken(token + 1); // not this sink's token: nothing
            await mux.InvokeAsync(() => 0);
            Assert.Equal(["Snapshot@0"], slow.Recorded.Described);

            // A re-attach brings it back in step by itself; the first lag's callback, arriving later, must not send a second snapshot.
            slow.Lag = false;
            mux.PostAttach(slow, 2, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            await mux.InvokeAsync(() => 0);
            Assert.Equal(0, await mux.LaggingSubscribersForTestAsync());
            slow.CatchUp(0);
            await mux.InvokeAsync(() => 0);
            fake.Emit("cd");
            await mux.FlushAsync();

            Assert.Equal(["Snapshot@0", "Snapshot@2", "Output@2:cd"], slow.Recorded.Described);
            Assert.Equal([(1L, 0L), (2L, 2L)], slow.Snapshots);

            // ... nor does a callback that comes after the sink has left.
            slow.Lag = true;
            fake.Emit("ef");
            await mux.FlushAsync();
            int cancelledBefore = slow.CatchUpCancellations;
            mux.PostDetach(slow);
            await mux.InvokeAsync(() => 0);
            Assert.Equal(cancelledBefore + 1, slow.CatchUpCancellations); // the sink is told nobody waits on it any more
            slow.CatchUp();
            await mux.InvokeAsync(() => 0);
            Assert.Equal(["Snapshot@0", "Snapshot@2", "Output@2:cd"], slow.Recorded.Described);
            Assert.Equal(0, mux.AttachedClients);
        }
    }

    [Fact]
    public async Task The_exit_resynchronises_a_lagging_subscriber_first_so_it_ends_on_the_final_screen()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            var slow = new LaggingFrameSink { Lag = true };
            mux.PostAttach(slow, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            fake.Emit("last words");
            fake.Exit(7);
            await mux.FlushAsync();

            Assert.Equal(["Snapshot@0", "Snapshot@10", "Exited:7"], slow.Recorded.Described);
            Assert.Equal(MuxProtocol.ResyncRequestId, slow.Snapshots[^1].RequestId);

            slow.CatchUp(); // the callback of the lag the exit already ended
            await mux.InvokeAsync(() => 0);
            Assert.Equal(["Snapshot@0", "Snapshot@10", "Exited:7"], slow.Recorded.Described);

            // The subscription then ends with the session, while that snapshot may still be on its way: the sink is
            // told nobody waits for it, although it had stopped lagging.
            int cancelled = slow.CatchUpCancellations;
            mux.Kill();
            await TestWait.UntilAsync(() => slow.CatchUpCancellations == cancelled + 1, "the departing subscriber's wait was cancelled");
        }
    }

    [Fact]
    public async Task A_resync_snapshot_the_sink_has_no_room_for_is_taken_again_later()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            var slow = new LaggingFrameSink { Lag = true, NoRoomForResync = true };
            mux.PostAttach(slow, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            fake.Emit("ab");
            await mux.FlushAsync();
            slow.CatchUp();
            await mux.InvokeAsync(() => 0);

            // Not taken, not dropped: still lagging, with a new token to call back with.
            Assert.Equal(["Snapshot@0"], slow.Recorded.Described);
            Assert.Equal(1, await mux.LaggingSubscribersForTestAsync());
            Assert.Equal(1, mux.AttachedClients);
            Assert.False(slow.DroppedAsTooSlow);
            Assert.Equal(2, slow.LagTokens.Count);
            Assert.NotEqual(slow.LagTokens[0], slow.LagTokens[1]);

            fake.Emit("cd"); // still not offered
            await mux.FlushAsync();
            slow.CatchUp(0); // the first wait's token is spent
            await mux.InvokeAsync(() => 0);
            Assert.Equal(["Snapshot@0"], slow.Recorded.Described);

            slow.NoRoomForResync = false;
            slow.Lag = false;
            slow.CatchUp();
            await mux.InvokeAsync(() => 0);
            fake.Emit("ef");
            await mux.FlushAsync();

            Assert.Equal(["Snapshot@0", "Snapshot@4", "Output@4:ef"], slow.Recorded.Described); // a snapshot of then, not the one refused
            Assert.Equal(0, await mux.LaggingSubscribersForTestAsync());
        }
    }

    [Fact]
    public async Task An_exit_whose_resync_found_no_room_is_announced_after_the_snapshot_that_follows()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            var slow = new LaggingFrameSink { Lag = true, NoRoomForResync = true };
            var other = new RecordingFrameSink();
            mux.PostAttach(slow, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            mux.PostAttach(other, 2, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            fake.Emit("last words");
            fake.Exit(7);
            await mux.FlushAsync();

            Assert.Equal(["Snapshot@0"], slow.Recorded.Described); // neither the final screen nor the exit yet
            Assert.Equal(["Snapshot@0", "Output@0:last words", "Exited:7"], other.Described);

            slow.NoRoomForResync = false;
            slow.CatchUp();
            await mux.InvokeAsync(() => 0);
            Assert.Equal(["Snapshot@0", "Snapshot@10", "Exited:7"], slow.Recorded.Described);
        }
    }

    [Fact]
    public async Task A_killed_session_gives_a_lagging_subscriber_its_final_screen_and_then_its_exit_room_or_not()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            var slow = new LaggingFrameSink { Lag = true, NoRoomForResync = true };
            mux.PostAttach(slow, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            fake.Emit("ab");
            await mux.FlushAsync();
            mux.Kill(); // the session ends here: there is no later turn for a resync that found no room
            await TestWait.UntilAsync(() => slow.Recorded.Described.Any(d => d.StartsWith("Exited:", StringComparison.Ordinal)), "the exit was announced");

            // The final screen first, taken although the sink had no room for a resync, then the exit: nothing else, and each once.
            IReadOnlyList<string> frames = slow.Recorded.Described;
            Assert.Equal(3, frames.Count);
            Assert.Equal(["Snapshot@0", "Snapshot@2"], frames.Take(2));
            Assert.StartsWith("Exited:", frames[2], StringComparison.Ordinal);
            Assert.Equal(MuxProtocol.ResyncRequestId, slow.Snapshots[^1].RequestId);
        }
    }

    [Fact]
    public async Task A_subscriber_whose_resync_snapshot_is_over_its_attach_limit_ends_as_too_slow()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            // What an attach of the empty screen costs, and then an attach that allows only a little more.
            var probe = new RecordingFrameSink();
            mux.PostAttach(probe, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            await mux.InvokeAsync(() => 0);
            int emptySnapshotBytes = probe.Frames.Single(f => f.Kind == MuxFrameKind.Snapshot).Payload.Length - MuxFrames.SnapshotHeaderBytes;
            mux.PostDetach(probe);

            var slow = new LaggingFrameSink { Lag = true };
            mux.PostAttach(slow, 2, 100, Presentation80x24, emptySnapshotBytes + 64);
            await mux.InvokeAsync(() => 0);
            Assert.Equal(1, mux.AttachedClients);

            for (int i = 0; i < 80; i++) fake.Emit($"a line of scrollback that makes the snapshot grow {i}\r\n");
            await mux.FlushAsync();
            slow.CatchUp(0);
            await mux.InvokeAsync(() => 0);

            Assert.True(slow.DroppedAsTooSlow);
            Assert.Equal(["Snapshot@0"], slow.Recorded.Described);
            Assert.Equal(0, mux.AttachedClients);
            Assert.False(mux.IsFaulted);
        }
    }

    [Fact]
    public async Task A_sink_that_never_lags_is_offered_every_output_frame_as_before()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            var plain = new RecordingFrameSink(); // the default OfferOutput: accept, or leave
            mux.PostAttach(plain, 1, 100, Presentation80x24, MuxProtocol.MaxFrameBytes);
            fake.Emit("ab");
            await mux.FlushAsync();
            plain.Accept = false;
            fake.Emit("cd");
            await mux.FlushAsync();

            Assert.Equal(["Snapshot@0", "Output@0:ab"], plain.Described);
            Assert.Equal(0, mux.AttachedClients); // refused, so dropped
        }
    }
}
