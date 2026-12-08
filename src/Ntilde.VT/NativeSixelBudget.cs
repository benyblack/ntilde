namespace Ntilde.VT;

/// <summary>
/// Charges native decoded pixels, fixed decoder scratch and admitted placement identities.
/// A drained handle remains charged until the disposal owner confirms successful disposal.
/// This is a pixel-storage budget, not a bound on whole-process RSS or GPU caches.
/// </summary>
internal sealed class NativeSixelBudget
{
    public const int MaxPlacements = 256;
    public const long MaxBytes = 64L * 1024 * 1024;
    private readonly object _gate = new();
    private readonly int _maxPlacements;
    private readonly long _maxBytes;
    private long _bytes;
    private int _placements;
    private bool _bound;

    /// <summary>
    /// Creates production-bounded accounting; test overrides may only reduce either ceiling.
    /// </summary>
    public NativeSixelBudget(int maxPlacements = MaxPlacements, long maxBytes = MaxBytes)
    {
        if (maxPlacements is < 1 or > MaxPlacements) throw new ArgumentOutOfRangeException(nameof(maxPlacements));
        if (maxBytes is < 1 or > MaxBytes) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _maxPlacements = maxPlacements;
        _maxBytes = maxBytes;
    }

    /// <summary>Retirement gates belong to one buffer generation; budgets can never migrate or be shared.</summary>
    internal void BindToBuffer()
    {
        lock (_gate)
        {
            if (_bound) throw new InvalidOperationException("A native SIXEL budget already belongs to a buffer.");
            _bound = true;
        }
    }

    /// <summary>One coherent observation; callers never combine counters from different admissions.</summary>
    public (int Placements, long Bytes) Usage { get { lock (_gate) return (_placements, _bytes); } }

    /// <summary>Reserves before decoder invocation, including scratch held by an undecoded handle.</summary>
    internal NativeSixelAllocation? TryReserve(int width, int height, int sourceChars)
    {
        if (width is < 1 or > SixelGeometry.DefaultMaxPixelDimension ||
            height is < 1 or > SixelGeometry.DefaultMaxPixelDimension ||
            sourceChars is < 1 or > SixelSourceBudget.DefaultMaxChars) return null;
        long pixels = (long)width * height;
        long live = pixels * sizeof(uint);
        long scratch = pixels * sizeof(ushort) + (SixelGeometry.DefaultMaxPaletteRegister + 1L) * sizeof(uint);
        lock (_gate)
        {
            if (_placements >= _maxPlacements || live + scratch > _maxBytes - _bytes) return null;
            _placements++;
            _bytes += live + scratch;
            return new NativeSixelAllocation(this, width, height, sourceChars, live, scratch);
        }
    }

    /// <summary>
    /// Whether <see cref="TryReserve"/> would admit every one of <paramref name="rasters"/> with nothing else charged:
    /// the set fits this budget on its own. Charges nothing. A state import asks before it stages anything, since
    /// a set that passes is never refused for the credit that the destination's outgoing owners still hold.
    /// <paramref name="rasters"/> is in the order they would be reserved. <paramref name="scratchHeld"/>: whether an
    /// owner keeps its decoder scratch after it is created (a renderer's deferred owner does, until it decodes; a
    /// headless source owner gives it back at once), which decides what the set peaks at.
    /// </summary>
    internal bool WouldAdmitAlone(IEnumerable<(int Width, int Height, int SourceChars)> rasters, bool scratchHeld)
    {
        int placements = 0;
        long bytes = 0;
        foreach ((int width, int height, int sourceChars) in rasters)
        {
            if (width is < 1 or > SixelGeometry.DefaultMaxPixelDimension ||
                height is < 1 or > SixelGeometry.DefaultMaxPixelDimension ||
                sourceChars is < 1 or > SixelSourceBudget.DefaultMaxChars) return false;
            long pixels = (long)width * height;
            long live = pixels * sizeof(uint);
            long scratch = pixels * sizeof(ushort) + (SixelGeometry.DefaultMaxPaletteRegister + 1L) * sizeof(uint);
            if (++placements > _maxPlacements || live + scratch > _maxBytes - bytes) return false; // what TryReserve asks
            bytes += scratchHeld ? live + scratch : live;
        }
        return true;
    }

    /// <summary>
    /// Claims the reserved first placement or charges a live alias without charging its pixels twice.
    /// All alias charges remain until the shared owner is actually disposed.
    /// </summary>
    internal bool TryAdmitPlacement(NativeSixelAllocation allocation)
    {
        lock (_gate)
        {
            RequireOwner(allocation);
            if (allocation.Released) return false;
            if (!allocation.Claimed) { allocation.Claimed = true; return true; }
            if (_placements >= _maxPlacements) return false;
            allocation.Placements++;
            _placements++;
            return true;
        }
    }

    /// <summary>
    /// Observes whether this budget still owns a charge; foreign allocations are rejected.
    /// </summary>
    internal bool IsActive(NativeSixelAllocation allocation)
    {
        lock (_gate) { RequireOwner(allocation); return !allocation.Released; }
    }

    /// <summary>
    /// Identifies a reserved owner that never acquired a placement and may be retired as unplaced.
    /// </summary>
    internal bool IsUnclaimed(NativeSixelAllocation allocation)
    {
        lock (_gate) { RequireOwner(allocation); return !allocation.Claimed && !allocation.Released; }
    }

    /// <summary>
    /// Credits decoder scratch once after decode succeeds or fails; retained pixel credit stays charged.
    /// </summary>
    internal void CompleteDecode(NativeSixelAllocation allocation)
    {
        lock (_gate)
        {
            RequireOwner(allocation);
            if (allocation.Released || allocation.ScratchReleased) return;
            allocation.ScratchReleased = true;
            _bytes -= allocation.ScratchBytes;
        }
    }

    /// <summary>Only the owning lifetime/disposal boundary can release an allocation.</summary>
    internal void CompleteDisposal(NativeSixelAllocation allocation)
    {
        lock (_gate)
        {
            RequireOwner(allocation);
            if (allocation.Released) return;
            allocation.Released = true;
            _bytes -= allocation.PixelBytes + (allocation.ScratchReleased ? 0 : allocation.ScratchBytes);
            _placements -= allocation.Placements;
        }
    }

    /// <summary>
    /// Rejects foreign accounting before any reservation counters can change.
    /// </summary>
    private void RequireOwner(NativeSixelAllocation allocation)
    {
        if (!ReferenceEquals(allocation.Owner, this)) throw new InvalidOperationException("Foreign native SIXEL allocation.");
    }
}

/// <summary>Immutable decoder limits plus owner-only accounting; this is not a public release token.</summary>
internal sealed class NativeSixelAllocation
{
    internal NativeSixelBudget Owner { get; }
    internal long PixelBytes { get; }
    internal long ScratchBytes { get; }
    internal bool ScratchReleased { get; set; }
    internal bool Released { get; set; }
    internal bool Claimed { get; set; }
    internal int Placements { get; set; } = 1;
    public int Width { get; }
    public int Height { get; }
    public int SourceChars { get; }

    internal NativeSixelAllocation(NativeSixelBudget owner, int width, int height, int sourceChars, long pixels, long scratch)
    {
        Owner = owner;
        Width = width;
        Height = height;
        SourceChars = sourceChars;
        PixelBytes = pixels;
        ScratchBytes = scratch;
    }
}
