namespace Ntilde.VT;

public partial class TerminalBuffer
{
    private bool CurrentThreadHoldsBufferLock => Lock.RecursiveReadCount != 0 || Lock.RecursiveWriteCount != 0;

    /// <summary>Headless sources have no native callbacks; dispose only those owned handles after leaving all VT locks.</summary>
    internal void DisposeRetiredHeadlessSixelSources()
    {
        if (NativeSixelBudget is null || _retiredImageHandles.IsEmpty || CurrentThreadHoldsBufferLock) return;
        var retired = new List<object>();
        DrainRetiredImageHandles(retired, long.MaxValue, headlessSourcesOnly: true);
        foreach (var handle in retired)
        {
            // The filtered drain never hands a renderer's native/opaque owner to this consumer.
            try { ((NativeSixelSourceOwner)handle).Dispose(); }
            catch { RetryRetiredImageDisposal(handle); }
        }

        // What was disposed returned its admission credit: placements an import left waiting for it get it now, also
        // when the owners were pinned by a snapshot that has only just ended.
        if (retired.Count > 0) RetryAwaitingNativeSixels();
    }
}
