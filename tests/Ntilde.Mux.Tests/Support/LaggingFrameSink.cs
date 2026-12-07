using Ntilde.Mux.Contracts;

namespace Ntilde.Mux.Tests.Support;

/// <summary>
/// A sink whose peer accepts a resync and can be told to have no room for output: while <see cref="Lag"/> is set it
/// answers <see cref="MuxOfferResult.Lagging"/> and keeps what the session gave it to call back with, so a test can
/// say when it has "caught up". Everything it accepts goes to <see cref="Recorded"/>.
/// </summary>
internal sealed class LaggingFrameSink : IMuxFrameSink
{
    private readonly object _gate = new();
    private readonly List<(IMuxLagObserver Observer, long Token)> _waiting = new();

    public RecordingFrameSink Recorded { get; } = new();

    /// <summary>No room for the next output frame.</summary>
    public bool Lag { get; set; }

    /// <summary>No room for a resync snapshot either: it is not taken, and the sink goes on lagging.</summary>
    public bool NoRoomForResync { get; set; }

    public bool DroppedAsTooSlow { get; private set; }

    /// <summary>The token of every offer answered with <see cref="MuxOfferResult.Lagging"/>, in order.</summary>
    public IReadOnlyList<long> LagTokens { get { lock (_gate) return _waiting.Select(w => w.Token).ToArray(); } }

    public bool TryEnqueue(MuxOutboundFrame frame) => Recorded.TryEnqueue(frame);

    public MuxOfferResult OfferOutput(MuxOutboundFrame frame, IMuxLagObserver observer, long token)
    {
        if (!Lag) return TryEnqueue(frame) ? MuxOfferResult.Accepted : MuxOfferResult.Refused;
        lock (_gate) _waiting.Add((observer, token));
        return MuxOfferResult.Lagging;
    }

    public MuxOfferResult OfferResync(MuxOutboundFrame frame, IMuxLagObserver observer, long token, bool final = false)
    {
        if (final || !NoRoomForResync) return TryEnqueue(frame) ? MuxOfferResult.Accepted : MuxOfferResult.Refused;
        lock (_gate) _waiting.Add((observer, token));
        return MuxOfferResult.Lagging;
    }

    public void DropAsTooSlow() => DroppedAsTooSlow = true;

    /// <summary>How many times the session said it no longer waits on this sink.</summary>
    public int CatchUpCancellations { get; private set; }

    public void CancelCatchUp(IMuxLagObserver observer) => CatchUpCancellations++;

    /// <summary>Tells the session this sink has written what it had queued when it answered the <paramref name="index"/>th lagging offer (the last one by default).</summary>
    public void CatchUp(int index = -1)
    {
        (IMuxLagObserver observer, long token) = Waiting(index);
        observer.OnCaughtUp(this, token);
    }

    /// <summary>As <see cref="CatchUp"/>, with a token the session never gave this sink for that offer.</summary>
    public void CatchUpWithToken(long token, int index = 0) => Waiting(index).Observer.OnCaughtUp(this, token);

    private (IMuxLagObserver Observer, long Token) Waiting(int index)
    {
        lock (_gate) return index < 0 ? _waiting[^1] : _waiting[index];
    }

    /// <summary>Each Snapshot frame's request id and stream offset, in order.</summary>
    public IReadOnlyList<(long RequestId, long Seq)> Snapshots =>
        Recorded.Frames.Where(f => f.Kind == MuxFrameKind.Snapshot).Select(f =>
        {
            Assert.True(MuxFrames.TryParseSnapshot(f.Payload, out long requestId, out _, out long seq, out _));
            return (requestId, seq);
        }).ToArray();
}
