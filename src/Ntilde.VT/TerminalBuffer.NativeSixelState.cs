namespace Ntilde.VT;

public partial class TerminalBuffer
{
    private const string NativeSixelImportContext = "native SIXEL import";
    private const string NativeSixelStateContext = "native SIXEL state";

    /// <summary>Owns pre-admitted native wrappers until the atomic import cut; rollback disposal is outside VT locks.</summary>
    internal sealed class PreparedStateImport : IDisposable
    {
        internal required ValidatedBufferState Validated { get; set; }
        internal List<TerminalImage>? NativeImages { get; init; }

        /// <summary>
        /// Index-aligned with <see cref="NativeImages"/>: non-null where the staged placement takes over an owner the
        /// destination already holds instead of a newly reserved one. Such an owner is never this import's to dispose.
        /// </summary>
        internal NativeSixelAdoption?[]? Adoptions { get; init; }
        internal TerminalBuffer? Owner { get; init; }
        internal SixelCellSize? NativeMetrics { get; init; }
        internal bool Committed { get; set; }
        internal bool Disposed { get; private set; }

        /// <summary>
        /// Releases uncommitted owners outside VT locks, requeueing failed cleanup without early credit or exception replacement.
        /// </summary>
        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            if (Committed || NativeImages is null || Owner is not { } owner) return;
            bool queued = false;
            for (int i = 0; i < NativeImages.Count; i++)
            {
                // An adopted owner belongs to a placement the destination still shows: rollback leaves it alone.
                if (Adoptions?[i] is { } adoption) adoption.Spare.Dispose();
                else if (NativeImages[i] is { } staged) queued |= owner.DisposeStagedSixel(staged.ImageHandle); // null: staging stopped before it
            }
            NativeImages.Clear();
            if (queued)
            {
                try { owner.Invalidate(); }
                catch { /* A host notification failure must not replace the original import refusal. */ }
            }
        }
    }

    /// <summary>
    /// A live native owner of the destination that a staged placement takes over (<see cref="StageAdoptableNativeSixels"/>),
    /// and a provisional source of the same data to fall back on if that owner has left the buffer by the commit.
    /// </summary>
    internal sealed record NativeSixelAdoption(INativeSixelImage Handle, SixelSource Source, SixelSource Spare);

    private bool DisposeStagedSixel(object handle)
    {
        if (handle is SixelSource source)
        {
            source.Dispose();
            return false;
        }
        var native = (INativeSixelImage)handle;
        try { native.Dispose(); }
        catch
        {
            RetireUnplacedNativeSixel(native);
            return true;
        }
        return false;
    }

    /// <summary>Reserves all native work before resize/clear; prior owners remain charged until actual disposal.</summary>
    internal PreparedStateImport PrepareStateImport(TerminalStateSnapshot snapshot, IImageDecoder? decoder, AnsiParser? parser = null)
    {
        if (CurrentThreadHoldsBufferLock)
            throw new InvalidOperationException("State import must stage outside VT locks.");
        var validated = ValidateStateForImport(snapshot);
        if (NativeSixelBudget is not { } budget) return new() { Validated = validated };
        // Copy native placement facts before invoking any host decoder. Later stages consume
        // these private records rather than rereading mutable caller-owned placement DTOs.
        var states = (snapshot.Sixels ?? []).Select(state => new TerminalSixelImageState
        {
            Source = state.Source,
            X = state.X,
            Y = state.Y,
            Width = state.Width,
            Height = state.Height,
            Alt = state.Alt,
            ClipTop = state.ClipTop,
            ClipBottom = state.ClipBottom,
            ClipRight = state.ClipRight,
            NativeRaster = state.NativeRaster,
            SourceOnly = state.SourceOnly,
            Order = state.Order,
        }).ToList();
        if (!SixelSources.FitsRetentionSet(states.Count, states.Sum(state => (long)state.Source.Length)))
            throw StateTransferValidation.Reject(NativeSixelImportContext, "source retention cannot preserve the complete placement set");

        // The one refusal credit can cause: a set this budget could not hold with nothing else charged. A set that
        // passes is never refused for the credit the destination's outgoing owners still hold (see below).
        // In the order staging reserves, and with scratch as this destination's owners hold it. A renderer's owners
        // hold their scratch, so their order changes nothing but who gets what credit there is: newest first, for the
        // images nearest the screen. A headless owner returns its scratch at once, so what the set peaks at depends
        // on the order: the stream's own, in which the exporter (headless too) held it.
        bool newestFirst = decoder is not null;
        IEnumerable<TerminalSixelImageState> reserveOrder = newestFirst ? states.AsEnumerable().Reverse() : states;
        if (!budget.WouldAdmitAlone(reserveOrder.Where(state => !state.SourceOnly).Select(state =>
                (state.NativeRaster?.CanvasWidth ?? 0, state.NativeRaster?.CanvasHeight ?? 0, state.Source.Length)), scratchHeld: decoder is not null))
            throw StateTransferValidation.Reject(NativeSixelImportContext, "the placement set exceeds the admission budget on its own");

        var images = new List<TerminalImage>(states.Count);
        for (int i = 0; i < states.Count; i++) images.Add(null!); // filled newest first below; rollback skips what was not reached
        var adoptions = new NativeSixelAdoption?[states.Count];
        Dictionary<string, Queue<NativeSixelAdoption>>? adoptable = null;
        var prepared = new PreparedStateImport
        {
            Validated = validated,
            NativeImages = images,
            Adoptions = adoptions,
            Owner = this,
            NativeMetrics = snapshot.NativeSixelCellMetrics,
        };
        try
        {
            // The destination's own owners stay charged until they are actually disposed, which is after this
            // import (a renderer's are disposed at a later frame). Reserving a second owner for an image the
            // destination already shows would therefore need its credit twice, and a buffer showing more than
            // half the budget could not restore a snapshot of the very images it shows. So such an image keeps
            // the owner it has, and reserves nothing.
            adoptable = StageAdoptableNativeSixels(states);

            // Owners are matched in placement order, whatever order the rest reserves in: of several placements of one
            // image, the oldest takes the oldest owner and source, so retention goes on evicting the oldest first.
            for (int i = 0; adoptable is not null && i < states.Count; i++)
            {
                TerminalSixelImageState state = states[i];
                if (state.SourceOnly || !adoptable.TryGetValue(state.Source, out var queue) || !queue.TryDequeue(out var adoption)) continue;
                adoptions[i] = adoption;
                images[i] = NewNativeImportedPlacement(state, adoption.Handle, adoption.Source,
                    StateTransferValidation.RequirePresent(state.NativeRaster, "native SIXEL raster"));
            }

            // A headless set fits only in its own order (above). Once one of its placements finds no credit, the ones
            // after it wait too: reserving them now could take what the earlier, larger one needs for its scratch when
            // the credit comes back.
            bool deferTheRest = false;
            for (int step = 0; step < states.Count; step++)
            {
                int i = newestFirst ? states.Count - 1 - step : step;
                if (adoptions[i] is not null) continue;
                images[i] = CreateNativeImportedPlacement(states[i], budget, decoder, deferTheRest);
                deferTheRest |= !newestFirst && images[i].AwaitsNativeAdmission;
            }

            DisposeUnusedAdoptionSpares(adoptable);
            // Host decoding is a synchronous yield. Refresh the complete envelope validation
            // afterwards, before Resize/clear/commit, and never mix changed native DTOs with
            // wrappers already admitted from the previous facts. Caller-concurrent mutation
            // remains outside this DTO's existing ownership contract.
            prepared.Validated = ValidateStateForImport(snapshot);
            if (parser is not null) ValidateParserForImport(parser, snapshot);
            RequireUnchangedStagedNativeFacts(snapshot, prepared.NativeMetrics, images, states);
            return prepared;
        }
        catch
        {
            DisposeUnusedAdoptionSpares(adoptable);
            prepared.Dispose();
            throw;
        }
    }

    private static void DisposeUnusedAdoptionSpares(Dictionary<string, Queue<NativeSixelAdoption>>? adoptable)
    {
        if (adoptable is null) return;
        foreach (var queue in adoptable.Values)
            while (queue.TryDequeue(out var unused)) unused.Spare.Dispose();
    }

    /// <summary>
    /// Write lock held, before the destination's placements are cleared: takes the placements whose owners the staged
    /// import adopts out of the list, so that clearing neither retires those owners nor their sources. An owner that
    /// has left the buffer since staging (a resize between staging and commit can retire one) is not adopted: its
    /// staged placement falls back to its spare source and waits for admission like any other without credit.
    /// </summary>
    private void DetachAdoptedNativeSixelsNoLock(PreparedStateImport prepared)
    {
        if (prepared.NativeImages is not { } images || prepared.Adoptions is not { } adoptions) return;
        for (int i = 0; i < adoptions.Length; i++)
        {
            if (adoptions[i] is not { } adoption) continue;
            int index = _images.FindIndex(image => ReferenceEquals(image.ImageHandle, adoption.Handle));
            if (index >= 0 && ReferenceEquals(_images[index].SixelSource, adoption.Source) && adoption.Source.Data is not null)
            {
                _images.RemoveAt(index);
                adoption.Spare.Dispose();
                continue;
            }

            adoptions[i] = null;
            images[i].ImageHandle = adoption.Spare;
            images[i].SixelSource = adoption.Spare;
            images[i].AwaitsNativeAdmission = true;
        }
    }

    private bool _hasSixelsAwaitingAdmission; // write lock to set, read racily as a hint
    private readonly object _sixelAdmissionGate = new(); // one admission pass at a time; never taken under a VT lock
    private int _sixelAdmissionAgain;                    // a caller that found a pass running asks it for one more

    /// <summary>Whether a state import left native SIXEL placements waiting for admission credit (a hint, read without the lock).</summary>
    public bool HasNativeSixelsAwaitingAdmission => Volatile.Read(ref _hasSixelsAwaitingAdmission);

    /// <summary>
    /// Gives the placements a state import restored without their raster (<see cref="TerminalImage.AwaitsNativeAdmission"/>)
    /// an owner, as far as admission credit has come back, newest first. Call outside VT locks, where the host's decoder
    /// may run: a restore calls it once it has committed, when a headless destination's replaced owners are already
    /// disposed, and a host whose owners are disposed later (a renderer, at a frame) calls it after each such disposal.
    /// Reserves like a parse does, and never beyond the budget: with no credit it changes nothing and can be called again.
    /// </summary>
    /// <remarks>
    /// One pass runs at a time. A restore on a stream thread and a renderer's call can arrive together, and two passes
    /// over the same waiting placement would each wrap its one <see cref="SixelSource"/> in an owner: the loser's
    /// disposal would then release the source the winner's placement still shows. A caller that finds a pass running
    /// does not wait for it (the pass may be inside the host's decoder): it asks that pass to look once more, since the
    /// credit it came with may have arrived after the pass last looked.
    /// </remarks>
    /// <returns>How many placements this call gave an owner.</returns>
    public int AdmitAwaitingNativeSixels(IImageDecoder? decoder)
    {
        if (NativeSixelBudget is not { } budget || !HasNativeSixelsAwaitingAdmission || CurrentThreadHoldsBufferLock) return 0;
        if (decoder is not null and not INativeSixelDecoder) return 0;
        Volatile.Write(ref _sixelAdmissionDecoder, new AdmissionDecoder(decoder)); // for the retry when a pinned owner is released

        int admitted = 0;
        while (true)
        {
            if (!Monitor.TryEnter(_sixelAdmissionGate))
            {
                // The running pass reads this after it lets go of the gate, so a request made while it still holds
                // the gate (the second attempt below failing proves it does) is always seen.
                Volatile.Write(ref _sixelAdmissionAgain, 1);
                if (!Monitor.TryEnter(_sixelAdmissionGate)) break;
            }

            try
            {
                Volatile.Write(ref _sixelAdmissionAgain, 0);
                admitted += AdmitAwaitingNativeSixelsPass(budget, decoder);
            }
            finally { Monitor.Exit(_sixelAdmissionGate); }

            if (Volatile.Read(ref _sixelAdmissionAgain) == 0) break;
        }

        if (admitted > 0) Invalidate();
        return admitted;
    }

    private sealed record AdmissionDecoder(IImageDecoder? Decoder);
    private AdmissionDecoder? _sixelAdmissionDecoder;

    /// <summary>
    /// Outside VT locks, after this buffer disposed retired owners itself (a headless destination's, when the snapshot
    /// that pinned them ended): their credit is back, so the placements that waited for it are tried again, with the
    /// decoder the import that left them waiting was given.
    /// </summary>
    private void RetryAwaitingNativeSixels()
    {
        if (HasNativeSixelsAwaitingAdmission && Volatile.Read(ref _sixelAdmissionDecoder) is { } remembered)
            AdmitAwaitingNativeSixels(remembered.Decoder);
    }

    /// <summary>One pass, under <see cref="_sixelAdmissionGate"/> and outside VT locks.</summary>
    private int AdmitAwaitingNativeSixelsPass(NativeSixelBudget budget, IImageDecoder? decoder)
    {
        var waiting = new List<(TerminalImage Image, SixelSource Source, SixelRasterIntent Intent)>();
        AcquireWriteLock();
        try
        {
            foreach (TerminalImage image in _images)
            {
                if (!image.AwaitsNativeAdmission) continue;
                if (image.NativeRaster is { } intent && image.ImageHandle is SixelSource source && ReferenceEquals(image.SixelSource, source) && source.Data is not null)
                    waiting.Add((image, source, intent));
                else
                    image.AwaitsNativeAdmission = false; // its source expired: there is nothing left to decode, now or later
            }

            if (waiting.Count == 0) Volatile.Write(ref _hasSixelsAwaitingAdmission, false);
        }
        finally { Lock.ExitWriteLock(); }

        // In the order the import reserved in (PrepareStateImport): newest first for a renderer's owners, the stream's
        // own for headless ones, whose scratch comes back at once and makes the peak depend on the order.
        if (decoder is not null) waiting.Reverse();
        int admitted = 0;
        bool reachedEveryOne = true;
        for (int i = 0; i < waiting.Count; i++)
        {
            (TerminalImage image, SixelSource source, SixelRasterIntent intent) = waiting[i];
            if (source.Data is not { } data) continue; // expired since it was listed; the recount below stops waiting for it
            if (budget.TryReserve(intent.CanvasWidth, intent.CanvasHeight, data.Length) is not { } allocation)
            {
                reachedEveryOne = false;
                break;
            }

            INativeSixelImage? owner;
            try
            {
                owner = decoder is INativeSixelDecoder native ? native.DecodeNativeSixel(source, allocation) : new NativeSixelSourceOwner(source, allocation);
            }
            catch (Exception ex)
            {
                // A failed decoder may still own storage: its charge stays, as at parse time, and this placement is not
                // tried again (a host that polls while placements wait must not poll for one that cannot be decoded).
                TerminalLogger.Debug($"[SIXEL] Native decoder contract failed on a deferred admission: {ex.Message}");
                AcquireWriteLock();
                try { image.AwaitsNativeAdmission = false; }
                finally { Lock.ExitWriteLock(); }
                continue;
            }

            bool published = false;
            bool placementHolds;
            bool usable = owner is not null && ReferenceEquals(owner.Allocation, allocation) && ReferenceEquals(owner.Source, source);
            AcquireWriteLock();
            try
            {
                placementHolds = image.AwaitsNativeAdmission && ReferenceEquals(image.ImageHandle, source) && _images.Contains(image);
                if (usable && placementHolds && TryAdmitImageHandle(owner!))
                {
                    image.ImageHandle = owner!;
                    published = true;
                }

                // Admitted, or it cannot be (the host refused it, or broke its contract): either way it no longer waits.
                if (placementHolds) image.AwaitsNativeAdmission = false;
            }
            finally { Lock.ExitWriteLock(); }

            if (published) admitted++;
            else if (owner is null) budget.CompleteDisposal(allocation);
            else if (usable && !placementHolds) RetireUnplacedNativeSixel(owner); // the placement left while the host decoded: nothing shows this source now
            // Otherwise the owner stays charged and unplaced, as a parse leaves one whose decoder broke its contract. It
            // wraps the source its placement still holds, so disposing it here would release that.
        }

        // Nothing is left waiting once every listed placement was dealt with, unless an import has added more since.
        if (reachedEveryOne && waiting.Count > 0)
        {
            AcquireWriteLock();
            try
            {
                if (!_images.Exists(static image => image.AwaitsNativeAdmission && image.SixelSource?.Data is not null))
                    Volatile.Write(ref _hasSixelsAwaitingAdmission, false);
            }
            finally { Lock.ExitWriteLock(); }
        }

        return admitted;
    }

    /// <summary>
    /// The destination's live native owners an import may take over, by source data, each with a spare provisional
    /// source; null when there are none. Read lock only, before any host callback. An owner qualifies when exactly one
    /// placement shows it, its source is still retained, and it has neither failed nor been disposed.
    /// </summary>
    private Dictionary<string, Queue<NativeSixelAdoption>>? StageAdoptableNativeSixels(List<TerminalSixelImageState> states)
    {
        if (states.Count == 0) return null;
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in states) if (!state.SourceOnly) wanted.Add(state.Source);
        if (wanted.Count == 0) return null;

        Dictionary<string, Queue<NativeSixelAdoption>>? adoptable = null;
        Lock.EnterReadLock();
        try
        {
            var seen = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            foreach (TerminalImage image in _images)
                seen[image.ImageHandle] = seen.GetValueOrDefault(image.ImageHandle) + 1;
            foreach (TerminalImage image in _images)
            {
                if (image.ImageHandle is not INativeSixelImage native || image.SixelSource is not { Data: { } data } source ||
                    !ReferenceEquals(native.Source, source) || seen[native] != 1 || !wanted.Contains(data) ||
                    !ReferenceEquals(native.Allocation.Owner, NativeSixelBudget) || !native.Allocation.Owner.IsActive(native.Allocation) ||
                    native.DecodeState is NativeSixelDecodeState.Failed or NativeSixelDecodeState.Disposed) continue;
                adoptable ??= new(StringComparer.Ordinal);
                if (!adoptable.TryGetValue(data, out var queue)) adoptable[data] = queue = new();
                queue.Enqueue(new NativeSixelAdoption(native, source, SixelSources.CreateProvisional(data)));
            }
        }
        finally { Lock.ExitReadLock(); }
        return adoptable;
    }

    /// <summary>Builds an unpublished placement from private facts and a bounded owner; it commits no retained source.</summary>
    private TerminalImage CreateNativeImportedPlacement(TerminalSixelImageState state, NativeSixelBudget budget, IImageDecoder? decoder, bool defer)
    {
        var intent = StateTransferValidation.RequirePresent(state.NativeRaster, "native SIXEL raster");
        if (state.SourceOnly)
        {
            SixelSource sourceOnly = SixelSources.CreateProvisional(state.Source);
            return NewNativeImportedPlacement(state, sourceOnly, sourceOnly, intent);
        }

        // The set fits the budget on its own (PrepareStateImport), so no credit here means the destination's
        // outgoing owners hold it. They return it when they are disposed, after this import: until then the
        // placement is what one parsed under the same pressure is, its source and its layout, and it is given
        // its raster as soon as the credit is back (AdmitAwaitingNativeSixels).
        if (defer || budget.TryReserve(intent.CanvasWidth, intent.CanvasHeight, state.Source.Length) is not { } allocation)
        {
            SixelSource waiting = SixelSources.CreateProvisional(state.Source);
            TerminalImage image = NewNativeImportedPlacement(state, waiting, waiting, intent);
            image.AwaitsNativeAdmission = true;
            return image;
        }

        object handle = CreateNativeImportOwner(state.Source, allocation, budget, decoder, out SixelSource source);
        return NewNativeImportedPlacement(state, handle, source, intent);
    }

    private static TerminalImage NewNativeImportedPlacement(TerminalSixelImageState state, object handle, SixelSource source, SixelRasterIntent intent) =>
        new(handle, state.X, state.Y, state.Width, state.Height)
        {
            IsSixelImage = true,
            IsAltScreenImage = state.Alt,
            SixelSource = source,
            NativeRaster = intent,
            ClipTopRows = state.ClipTop,
            ClipBottomRows = state.ClipBottom,
            ClipRightColumns = state.ClipRight,
        };

    /// <summary>Invokes the host for a reserved owner and retains unknown failed allocations rather than crediting unproved disposal.</summary>
    private INativeSixelImage CreateNativeImportOwner(string data, NativeSixelAllocation allocation, NativeSixelBudget budget,
        IImageDecoder? decoder, out SixelSource source)
    {
        source = SixelSources.CreateProvisional(data);
        if (decoder is null) return new NativeSixelSourceOwner(source, allocation);
        if (decoder is not INativeSixelDecoder native)
        {
            source.Dispose();
            budget.CompleteDisposal(allocation);
            throw StateTransferValidation.Reject(NativeSixelImportContext, "decoder does not honor bounded ownership");
        }
        INativeSixelImage? owner;
        try { owner = native.DecodeNativeSixel(source, allocation); }
        catch
        {
            source.Dispose();
            throw; // Unknown decoder failure may own resources: retain its bounded charge.
        }
        if (owner is null)
        {
            source.Dispose();
            budget.CompleteDisposal(allocation);
            throw StateTransferValidation.Reject(NativeSixelImportContext, "decoder refused the admitted source");
        }
        if (!ReferenceEquals(owner.Allocation, allocation) || !ReferenceEquals(owner.Source, source))
        {
            source.Dispose();
            throw StateTransferValidation.Reject(NativeSixelImportContext, "decoder ownership contract failed");
        }
        return owner;
    }

    /// <summary>
    /// Checks the parser half only for whole Restore, including native canonical agreement before and after host decoding.
    /// </summary>
    internal void ValidateParserForImport(AnsiParser parser, TerminalStateSnapshot snapshot)
    {
        AnsiParser.ValidateOutputTail(snapshot.DecoderTail);
        if (snapshot.Parser is not { } state) return;
        parser.ValidateParserState(state);
        if (NativeSixelBudget is not null && snapshot.NativeSixelCellMetrics is { } metrics &&
            ParserCellMetrics(state) != metrics)
            throw StateTransferValidation.Reject(NativeSixelStateContext, "parser and buffer canonical metrics disagree");
    }

    /// <summary>
    /// Rejects changed source, placement, crop or metric facts after the synchronous host callback before any state effect.
    /// </summary>
    private static void RequireUnchangedStagedNativeFacts(TerminalStateSnapshot snapshot, SixelCellSize? metrics, List<TerminalImage> images, List<TerminalSixelImageState> stagedStates)
    {
        var states = snapshot.Sixels ?? [];
        if (snapshot.NativeSixelCellMetrics != metrics || states.Count != images.Count)
            throw StateTransferValidation.Reject(NativeSixelImportContext, "decoder callback changed staged metrics or placement count");
        for (int i = 0; i < states.Count; i++)
        {
            var state = states[i];
            var image = images[i];
            if (state.X != image.CellX || state.Y != image.CellY || state.Width != image.CellWidth || state.Height != image.CellHeight ||
                state.Alt != image.IsAltScreenImage || state.ClipTop != image.ClipTopRows || state.ClipBottom != image.ClipBottomRows ||
                state.Order != stagedStates[i].Order || state.ClipRight != image.ClipRightColumns || state.NativeRaster != image.NativeRaster ||
                state.SourceOnly != stagedStates[i].SourceOnly ||
                !string.Equals(state.Source, image.SixelSource?.Data, StringComparison.Ordinal))
                throw StateTransferValidation.Reject(NativeSixelImportContext, "decoder callback changed staged placement facts or source availability");
        }
    }

    private static SixelCellSize? ParserCellMetrics(AnsiParserState state) =>
        state.SixelCellWidthPx is float width && state.SixelCellHeightPx is float height ? new(width, height) : null;

    /// <summary>Rejects native geometry and semantics before any target state, source or decoder effect.</summary>
    private static void ValidateNativeSixelState(TerminalStateSnapshot snapshot)
    {
        if (snapshot.RequiredSixelRasterPolicy != SixelRasterPolicy.PresenterNativeVersion)
            throw StateTransferValidation.Reject(NativeSixelStateContext, "policy does not match the admitted native generation");
        RequireNativeSixelMetrics(snapshot.NativeSixelCellMetrics);
        if (snapshot.Sixels is not { } states) return;
        if (states.Count > SixelSourceBudget.DefaultMaxSources)
            throw StateTransferValidation.Reject(NativeSixelStateContext, "placement source count exceeds its bound");
        long chars = 0;
        foreach (var entry in states)
        {
            var state = StateTransferValidation.RequirePresent(entry, "native SIXEL placement");
            var source = StateTransferValidation.RequirePresent(state.Source, "native SIXEL source");
            var intent = StateTransferValidation.RequirePresent(state.NativeRaster, "native SIXEL intent");
            chars += source.Length;
            if (source.Length == 0 || chars > SixelSourceBudget.DefaultMaxChars || !AnsiParser.IsSixel(source) ||
                intent.Version != SixelRasterPolicy.PresenterNativeVersion ||
                SixelGeometry.Measure(source) != (intent.CanvasWidth, intent.CanvasHeight))
                throw StateTransferValidation.Reject(NativeSixelStateContext, "source canvas or policy is invalid");
            if (state.X < 0 || state.X >= snapshot.Cols || state.Y < -SixelGeometry.DefaultMaxPixelDimension ||
                state.Y >= (state.Alt ? snapshot.Rows : (long)snapshot.Rows + snapshot.ScrollbackRowCount) ||
                state.Width is < 1 or > SixelGeometry.DefaultMaxPixelDimension ||
                state.Height is < 1 or > SixelGeometry.DefaultMaxPixelDimension ||
                state.ClipTop < 0 || state.ClipTop > state.Height || state.ClipBottom < 0 || state.ClipBottom > state.Height ||
                state.ClipRight < 0 || state.ClipRight > state.Width)
                throw StateTransferValidation.Reject("native SIXEL placement", "geometry is outside its bounded domain");
        }
    }
}
