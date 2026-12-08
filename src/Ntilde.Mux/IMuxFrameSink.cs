using Ntilde.Mux.Contracts;

namespace Ntilde.Mux;

/// <summary>What a sink did with an output frame (<see cref="IMuxFrameSink.OfferOutput"/>).</summary>
internal enum MuxOfferResult
{
    /// <summary>Taken: the sink follows the stream.</summary>
    Accepted,

    /// <summary>Not taken, for lack of room: the sink stays subscribed and waits for a resync.</summary>
    Lagging,

    /// <summary>Not taken, and the sink is gone: the session unsubscribes it.</summary>
    Refused,
}

/// <summary>Who a lagging sink tells that it has caught up: the session whose output it refused (<see cref="IMuxFrameSink.OfferOutput"/>).</summary>
internal interface IMuxLagObserver
{
    /// <summary>
    /// Everything <paramref name="sink"/> had queued when it answered <see cref="MuxOfferResult.Lagging"/> to the offer
    /// that carried <paramref name="token"/> has been written. Called once per such answer, from any thread; never blocks.
    /// </summary>
    void OnCaughtUp(IMuxFrameSink sink, long token);
}

/// <summary>Where a session offers frames: a server connection in production, a recorder in tests.</summary>
internal interface IMuxFrameSink
{
    /// <summary>
    /// Offers a frame. Called on a session's parse thread, so it must never block. A sink that keeps
    /// the frame takes its own reference (<see cref="MuxOutboundFrame.AddRef"/>); one that copies
    /// need not. Returning false means "drop me": the session unsubscribes the sink.
    /// </summary>
    bool TryEnqueue(MuxOutboundFrame frame);

    /// <summary>
    /// Offers one frame that sits at a position of a session's stream, on that session's parse thread: a chunk's
    /// <see cref="MuxFrameKind.Output"/> frame, or a <see cref="MuxFrameKind.FileTransfer"/> frame that precedes it. Never
    /// blocks. A sink that has no room for it, and whose peer accepts a resync (<see cref="HelloParams.Resync"/>),
    /// answers <see cref="MuxOfferResult.Lagging"/> instead of leaving: it has not taken the frame, the session sends it
    /// nothing more that sits at a stream position, and the sink tells <paramref name="observer"/> once, with
    /// <paramref name="token"/>, when everything it had queued before this offer has been written
    /// (<see cref="IMuxLagObserver.OnCaughtUp"/>). The session then brings it back in step with a snapshot. No
    /// callback is allocated per frame: this is the output path. Default: accept or leave, as <see cref="TryEnqueue"/> does.
    /// </summary>
    MuxOfferResult OfferOutput(MuxOutboundFrame frame, IMuxLagObserver observer, long token) =>
        TryEnqueue(frame) ? MuxOfferResult.Accepted : MuxOfferResult.Refused;

    /// <summary>
    /// Offers a lagging sink the snapshot that brings it back in step, on the session's parse thread: never blocks. A
    /// sink that has no room for it now (another session's snapshot is still queued) answers
    /// <see cref="MuxOfferResult.Lagging"/> again, with the same promise as <see cref="OfferOutput"/>: it has not taken
    /// the frame, it goes on lagging, and it tells <paramref name="observer"/> with <paramref name="token"/> when what
    /// it has queued is written, so the session can take a new snapshot then. <paramref name="final"/>: the session
    /// is ending and there is no later, so the sink takes the frame whatever room it has (or leaves, if it is gone);
    /// it never answers <see cref="MuxOfferResult.Lagging"/>. The offer takes the place of any earlier wait of
    /// <paramref name="observer"/> on this sink (the session does not cancel it first): a sink that times how long it
    /// has been waited on goes on timing from when that wait began. Default: accept or leave.
    /// </summary>
    MuxOfferResult OfferResync(MuxOutboundFrame frame, IMuxLagObserver observer, long token, bool final = false) =>
        TryEnqueue(frame) ? MuxOfferResult.Accepted : MuxOfferResult.Refused;

    /// <summary>
    /// The lag this sink answered <see cref="MuxOfferResult.Lagging"/> for is over without its callback (the sink
    /// re-attached, or was resynchronised at the child's exit), or the sink has left the session: <paramref name="observer"/>
    /// no longer waits to hear from it, nor for a resync snapshot it was given to be written. Parse thread; must not
    /// block or throw. Default: ignored.
    /// </summary>
    void CancelCatchUp(IMuxLagObserver observer)
    {
    }

    /// <summary>
    /// The session could not bring this sink back in step after <see cref="MuxOfferResult.Lagging"/> (its resync
    /// snapshot failed): the sink ends as a too-slow client does. Parse thread; must not block or throw. Default: ignored.
    /// </summary>
    void DropAsTooSlow()
    {
    }

    /// <summary>
    /// True when this peer negotiated protocol v2 or later and so understands <c>sessionChanged</c> and
    /// <c>killed</c> (Phase 3 spec §2). Default false: no unsolicited session events.
    /// </summary>
    bool WantsSessionEvents => false;

    /// <summary>
    /// The session's parse thread reports this sink's subscription to it: after every attach (refused,
    /// failed or subscribed - the state that actually resulted) and whenever the sink leaves (detach,
    /// dropped, fault, terminal exit). The parse thread is the only writer of read-only state, so a
    /// sink that enforces it (the connection drops input and resizes) must take it from here, never
    /// from the request it sent. Must not block or throw. Default: ignored.
    /// </summary>
    void OnSubscriptionState(Guid sessionId, bool subscribed, bool readOnly)
    {
    }
}
