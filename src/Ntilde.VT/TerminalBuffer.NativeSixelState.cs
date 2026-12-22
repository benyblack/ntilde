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
        /// Index-aligned with <see cref="NativeImages"/>: non-null where the staged placement keeps an owner the
        /// destination already shows instead of a newly reserved one. Such an owner is never this import's to dispose.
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
                else queued |= owner.DisposeStagedSixel(NativeImages[i].ImageHandle);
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
    /// A live native owner of the destination that a staged placement keeps (<see cref="StageAdoptableNativeSixels"/>):
    /// the owner, the source it shows, that source's text as staged (the source itself can expire before the commit), and
    /// a provisional source of the same text for the placement to fall back on if the owner has left the buffer by then.
    /// </summary>
    internal sealed record NativeSixelAdoption(INativeSixelImage Handle, SixelSource Source, string Data, SixelSource Spare);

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
        var images = new List<TerminalImage>(states.Count);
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
            // The destination's own owners stay charged until they are actually disposed, which is after this import
            // (a renderer's are disposed at a later frame). Reserving a second owner for an image the destination
            // already shows would need its credit twice, so a buffer showing more than half the budget could not
            // restore a snapshot of the very images it shows. Such an image keeps the owner it has, and reserves and
            // decodes nothing. Matched in placement order: of several placements of one image, the oldest takes the
            // oldest owner. An image the destination does not show is reserved as before, and refused as before when
            // the owners still charged leave it no credit.
            (int Cols, int Rows) stagedGeometry = (snapshot.Cols, snapshot.Rows);
            adoptable = StageAdoptableNativeSixels(snapshot, states, decoder);
            for (int i = 0; i < states.Count; i++)
            {
                TerminalSixelImageState state = states[i];
                if (!state.SourceOnly && adoptable is not null && adoptable.TryGetValue(state.Source, out var queue) && queue.TryDequeue(out var adoption))
                {
                    adoptions[i] = adoption;
                    images.Add(NewNativeImportedPlacement(state, adoption.Handle, adoption.Source,
                        StateTransferValidation.RequirePresent(state.NativeRaster, "native SIXEL raster")));
                }
                else images.Add(CreateNativeImportedPlacement(state, budget, decoder));
            }

            DisposeUnusedAdoptionSpares(adoptable);
            // Host decoding is a synchronous yield. Refresh the complete envelope validation
            // afterwards, before Resize/clear/commit, and never mix changed native DTOs with
            // wrappers already admitted from the previous facts. Caller-concurrent mutation
            // remains outside this DTO's existing ownership contract.
            prepared.Validated = ValidateStateForImport(snapshot);
            if (parser is not null) ValidateParserForImport(parser, snapshot);
            RequireUnchangedStagedNativeFacts(snapshot, prepared.NativeMetrics, images, states, adoptions);
            RequireUnchangedAdoptionGeometry(snapshot, stagedGeometry, adoptions);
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
    /// The destination's live native owners an import may keep, by source text and in placement order, each with a
    /// spare provisional source; null when there are none. An owner qualifies when exactly one placement shows it, its
    /// source is still retained, its raster is the one that text measures to, and it has neither failed nor been
    /// disposed. Only for a snapshot of this buffer's own geometry: a whole Restore resizes the destination between
    /// staging and commit otherwise, and what a resize does to the placements staged here is not this import's to
    /// predict. And only an owner this import would itself create: without a host decoder that is a headless source
    /// owner, and with one it is an owner that decoder says it would make now
    /// (<see cref="INativeSixelDecoder.AcceptsExistingNativeSixel"/>), so keeping one can neither leave an image blank that
    /// a decode would have shown nor pass a limit a decode would have refused. The buffer is read under its read lock;
    /// the decoder is asked afterwards, outside it, as every host callback is, and inside a snapshot session begun
    /// before the read: an owner that is retired while the decoder is being asked is not handed to its disposer
    /// until the last answer is in, so the decoder is never shown a disposed owner.
    /// </summary>
    private Dictionary<string, Queue<NativeSixelAdoption>>? StageAdoptableNativeSixels(TerminalStateSnapshot snapshot, List<TerminalSixelImageState> states, IImageDecoder? decoder)
    {
        if (decoder is not (null or INativeSixelDecoder)) return null; // a decoder that cannot own a bounded raster gets none
        var wanted = new Dictionary<string, SixelRasterIntent>(StringComparer.Ordinal);
        foreach (var state in states)
            if (!state.SourceOnly && state.NativeRaster is { } intent) wanted.TryAdd(state.Source, intent);
        if (wanted.Count == 0) return null;

        if (decoder is not INativeSixelDecoder host) return QueueAdoptions(CollectAdoptionCandidates(snapshot, wanted, headless: true), host: null);
        int session = BeginSnapshotSession();
        try { return QueueAdoptions(CollectAdoptionCandidates(snapshot, wanted, headless: false), host); }
        finally { EndSnapshotSession(session); }
    }

    private List<(INativeSixelImage Native, SixelSource Source, string Data)> CollectAdoptionCandidates(
        TerminalStateSnapshot snapshot, Dictionary<string, SixelRasterIntent> wanted, bool headless)
    {
        Lock.EnterReadLock();
        try
        {
            return snapshot.Cols == Cols && snapshot.Rows == Rows ? CollectAdoptionCandidatesNoLock(wanted, headless) : [];
        }
        finally { Lock.ExitReadLock(); }
    }

    /// <summary>No VT lock held. Asks <paramref name="host"/>, when there is one, about each candidate and queues the accepted ones with their spares.</summary>
    private Dictionary<string, Queue<NativeSixelAdoption>>? QueueAdoptions(
        List<(INativeSixelImage Native, SixelSource Source, string Data)> candidates, INativeSixelDecoder? host)
    {
        Dictionary<string, Queue<NativeSixelAdoption>>? adoptable = null;
        foreach ((INativeSixelImage native, SixelSource source, string data) in candidates)
        {
            if (host is not null && !host.AcceptsExistingNativeSixel(native)) continue;
            adoptable ??= new(StringComparer.Ordinal);
            if (!adoptable.TryGetValue(data, out var queue)) adoptable[data] = queue = new();
            queue.Enqueue(new NativeSixelAdoption(native, source, data, SixelSources.CreateProvisional(data)));
        }

        return adoptable;
    }

    /// <summary>
    /// A VT lock held. The placements whose owners pass <see cref="IsAdoptableNativeSixel"/>, are of the kind this
    /// import creates (<paramref name="headless"/>: a source owner, else a decoder's) and hold the raster a wanted
    /// source's intent asks for.
    /// </summary>
    private List<(INativeSixelImage Native, SixelSource Source, string Data)> CollectAdoptionCandidatesNoLock(
        Dictionary<string, SixelRasterIntent> wanted, bool headless)
    {
        ImageHolders holders = CountImageHoldersNoLock();
        var candidates = new List<(INativeSixelImage Native, SixelSource Source, string Data)>();
        foreach (TerminalImage image in _images)
        {
            if (IsAdoptableNativeSixel(image, holders, out INativeSixelImage? native, out SixelSource? source, out string? data) &&
                native is NativeSixelSourceOwner == headless && HoldsWantedRaster(native, data, wanted))
                candidates.Add((native, source, data));
        }

        return candidates;
    }

    private static bool HoldsWantedRaster(INativeSixelImage native, string data, Dictionary<string, SixelRasterIntent> wanted) =>
        wanted.TryGetValue(data, out SixelRasterIntent? intent) &&
        native.Allocation.Width == intent.CanvasWidth && native.Allocation.Height == intent.CanvasHeight;

    /// <summary>
    /// The source a placement holds, and lets go of when it is retired: its own, or the one its handle is or wraps.
    /// </summary>
    private static SixelSource? PlacementSixelSource(TerminalImage image) =>
        image.SixelSource ?? image.ImageHandle as SixelSource ?? (image.ImageHandle as IDeferredSixelImage)?.Source;

    /// <summary>
    /// A VT lock held. Whether <paramref name="image"/>'s owner can go on under another placement of the same image: a
    /// live native owner of this buffer's budget, shown by this one placement only, with its source still retained,
    /// live in this buffer's source budget (a retired source has its text only until what retired it is disposed) and
    /// used by this one placement only: another placement that holds the same source lets go of it when the import
    /// clears it, and the kept owner would be left without its text. Neither the owner nor its source may be held
    /// elsewhere (<see cref="ImageHolders.Elsewhere"/>): by a retained Kitty image, which the import releases and so
    /// queues for disposal, or by a handle already on its way to disposal, and no handle that is or wraps the source
    /// may ever have been sent that way (<see cref="SixelSource.ReleaseStarted"/>).
    /// </summary>
    private bool IsAdoptableNativeSixel(TerminalImage image, ImageHolders holders,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out INativeSixelImage? native,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SixelSource? source,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? data)
    {
        native = image.ImageHandle as INativeSixelImage;
        source = image.SixelSource;
        data = source?.Data;
        return native is not null && source is not null && data is not null &&
            holders.ShownBy.GetValueOrDefault(native) == 1 && holders.SourceUsedBy.GetValueOrDefault(source) == 1 &&
            ReferenceEquals(native.Source, source) && SixelSources.IsLive(source) &&
            !holders.Elsewhere.Contains(native) && !holders.Elsewhere.Contains(source) &&
            !source.ReleaseStarted && !IsOnItsWayToDisposal(native) &&
            ReferenceEquals(native.Allocation.Owner, NativeSixelBudget) && native.Allocation.Owner.IsActive(native.Allocation) &&
            native.DecodeState is not (NativeSixelDecodeState.Failed or NativeSixelDecodeState.Disposed);
    }

    /// <summary>
    /// Who holds the buffer's image objects, by reference, counted in one pass over the placements:
    /// how many placements show each handle, how many hold each SIXEL source, and what is held
    /// <see cref="Elsewhere"/>: every handle a retained Kitty image holds, with the SIXEL source it is or wraps.
    /// A host decoder may hand out
    /// one object, or one source under several wrappers, for more than one image; whichever of them is released
    /// disposes the source, and a kept owner would be left without its text.
    /// </summary>
    private sealed class ImageHolders
    {
        internal Dictionary<object, int> ShownBy { get; } = new(ReferenceEqualityComparer.Instance);
        internal Dictionary<SixelSource, int> SourceUsedBy { get; } = new(ReferenceEqualityComparer.Instance);
        internal HashSet<object> Elsewhere { get; } = new(ReferenceEqualityComparer.Instance);
    }

    /// <summary>A VT lock held. One pass over the placements and the retained Kitty images.</summary>
    private ImageHolders CountImageHoldersNoLock()
    {
        var holders = new ImageHolders();
        foreach (TerminalImage image in _images)
        {
            holders.ShownBy[image.ImageHandle] = holders.ShownBy.GetValueOrDefault(image.ImageHandle) + 1;
            if (PlacementSixelSource(image) is { } used) holders.SourceUsedBy[used] = holders.SourceUsedBy.GetValueOrDefault(used) + 1;
        }

        foreach (KittyImageAsset asset in _kittyImageAssets)
        {
            AddHeldElsewhere(holders.Elsewhere, asset.Handle, HandleSixelSource(asset.Handle));
            if (asset.Animation is not { } animation) continue;
            foreach (object handle in animation.Frames.Select(static frame => frame.Handle)) AddHeldElsewhere(holders.Elsewhere, handle, HandleSixelSource(handle));
        }

        return holders;
    }

    /// <summary>
    /// Whether <paramref name="handle"/> is queued for disposal or was handed to its disposer. One lookup under the
    /// lifetime gate: the handles that ever went that way are not walked, however many are still reachable, and the
    /// sources they held are known by <see cref="SixelSource.ReleaseStarted"/>.
    /// </summary>
    private bool IsOnItsWayToDisposal(object handle)
    {
        lock (_imageHandleGate)
            return _imageHandleLifetimes.TryGetValue(handle, out ImageHandleLifetime? lifetime) && (lifetime.Pending || lifetime.HandedOff);
    }

    private static void AddHeldElsewhere(HashSet<object> elsewhere, object? handle, SixelSource? source)
    {
        if (handle is not null) elsewhere.Add(handle);
        if (source is not null) elsewhere.Add(source);
    }

    /// <summary>The SIXEL source a live handle is or wraps. Not for a handle that was handed to its disposer.</summary>
    private static SixelSource? HandleSixelSource(object? handle) =>
        handle as SixelSource ?? (handle as IDeferredSixelImage)?.Source ?? (handle as INativeSixelImage)?.Source;

    /// <summary>
    /// Marks the source a handle on its way out is or wraps (<see cref="SixelSource.ReleaseStarted"/>). The handle
    /// must be queued whatever it answers: one whose own disposal failed part-way may refuse the read, and that must
    /// neither replace the failure being reported nor keep the handle out of the retry queue.
    /// </summary>
    private static void MarkSourceReleaseStarted(object handle)
    {
        try
        {
            if (HandleSixelSource(handle) is { } source) source.ReleaseStarted = true;
        }
        catch (Exception ex)
        {
            TerminalLogger.Debug($"[SIXEL] A retiring image handle did not give its source: {ex.GetType().Name}.");
        }
    }

    /// <summary>
    /// Write lock held, before the destination's placements are cleared: takes the placements whose owners the staged
    /// import keeps out of the list, so that clearing retires neither those owners nor their sources. Each is checked
    /// again first, since a host decoder ran between staging and here: an owner that has left the buffer, gained a
    /// second placement, come to share its source with another placement or another handle, lost its source or failed
    /// since is not kept. Its staged placement then falls back to its spare
    /// source and is restored as a placement that found no credit is, with its source and its layout and no raster
    /// (nothing can be reserved or decoded under this lock). The placements are counted once and unlinked in one
    /// pass, however many there are of other kinds.
    /// </summary>
    private void DetachAdoptedNativeSixelsNoLock(PreparedStateImport prepared)
    {
        if (prepared.NativeImages is not { } images || prepared.Adoptions is not { } adoptions ||
            !Array.Exists(adoptions, static adoption => adoption is not null)) return;
        ImageHolders holders = CountImageHoldersNoLock();
        var placementOf = new Dictionary<object, TerminalImage>(ReferenceEqualityComparer.Instance);
        foreach (TerminalImage image in _images) placementOf[image.ImageHandle] = image; // one per handle wherever it matters: an owner two placements show is not kept
        var kept = new HashSet<TerminalImage>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < adoptions.Length; i++)
        {
            if (adoptions[i] is not { } adoption) continue;
            if (placementOf.TryGetValue(adoption.Handle, out TerminalImage? placement) && IsStillAdoptable(placement, adoption, holders) && kept.Add(placement))
            {
                adoption.Spare.Dispose();
                continue;
            }

            TerminalLogger.Debug("[SIXEL] An owner a state import meant to keep left the buffer before the commit; its placement is restored without a raster.");
            adoptions[i] = null;
            images[i].ImageHandle = adoption.Spare;
            images[i].SixelSource = adoption.Spare;
        }

        if (kept.Count > 0) _images.RemoveAll(kept.Contains);
    }

    /// <summary>
    /// Write lock held. Whether the placement that shows <paramref name="adoption"/>'s owner still qualifies as it
    /// did at staging, with the same source and the same text.
    /// </summary>
    private bool IsStillAdoptable(TerminalImage placement, NativeSixelAdoption adoption, ImageHolders holders) =>
        ReferenceEquals(placement.SixelSource, adoption.Source) &&
        IsAdoptableNativeSixel(placement, holders, out _, out _, out string? data) &&
        string.Equals(data, adoption.Data, StringComparison.Ordinal);

    /// <summary>Builds an unpublished placement from private facts and a bounded owner; it commits no retained source.</summary>
    private TerminalImage CreateNativeImportedPlacement(TerminalSixelImageState state, NativeSixelBudget budget, IImageDecoder? decoder)
    {
        var intent = StateTransferValidation.RequirePresent(state.NativeRaster, "native SIXEL raster");
        SixelSource source;
        object handle;
        if (state.SourceOnly)
        {
            source = SixelSources.CreateProvisional(state.Source);
            handle = source;
        }
        else
        {
            handle = CreateNativeImportOwner(state.Source, intent, budget, decoder, out source);
        }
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

    /// <summary>Reserves before invoking the host and retains unknown failed allocations rather than crediting unproved disposal.</summary>
    private INativeSixelImage CreateNativeImportOwner(string data, SixelRasterIntent intent, NativeSixelBudget budget,
        IImageDecoder? decoder, out SixelSource source)
    {
        var allocation = budget.TryReserve(intent.CanvasWidth, intent.CanvasHeight, data.Length)
            ?? throw StateTransferValidation.Reject(NativeSixelImportContext, "outstanding owners leave insufficient admission credit");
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
    private static void RequireUnchangedStagedNativeFacts(TerminalStateSnapshot snapshot, SixelCellSize? metrics, List<TerminalImage> images,
        List<TerminalSixelImageState> stagedStates, NativeSixelAdoption?[] adoptions)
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
                // A kept owner's source belongs to the destination and can expire under a host callback; that is the
                // commit's to notice (DetachAdoptedNativeSixelsNoLock), not a change to the snapshot's facts.
                !string.Equals(state.Source, adoptions[i] is { } adoption ? adoption.Data : image.SixelSource?.Data, StringComparison.Ordinal))
                throw StateTransferValidation.Reject(NativeSixelImportContext, "decoder callback changed staged placement facts or source availability");
        }
    }

    /// <summary>
    /// Owners are kept only for a snapshot of the destination's own geometry, read before the host's decoder ran. A
    /// snapshot whose geometry changed under a callback, even to another valid one, would have the destination
    /// resized over the owners it kept, so it is refused like any other changed staged fact.
    /// </summary>
    private static void RequireUnchangedAdoptionGeometry(TerminalStateSnapshot snapshot, (int Cols, int Rows) staged, NativeSixelAdoption?[] adoptions)
    {
        if ((snapshot.Cols, snapshot.Rows) != staged && Array.Exists(adoptions, static adoption => adoption is not null))
            throw StateTransferValidation.Reject(NativeSixelImportContext, "decoder callback changed the geometry owners were kept for");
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
