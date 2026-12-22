namespace Ntilde.VT;

/// <summary>Bounds retained SIXEL text across one pane/session, evicting retired sources before oldest live sources.</summary>
public sealed class SixelSourceBudget
{
    public const int DefaultMaxChars = 2 * 1024 * 1024;
    public const int DefaultMaxSources = 256;
    private readonly object _gate = new();
    private readonly LinkedList<SixelSource> _sources = new();
    private readonly LinkedList<SixelSource> _retiredSources = new();
    private readonly int _maxChars;
    private readonly int _maxSources;
    private int _retainedChars;
    private long _evictionVersion;
    private int _snapshotChars;
    private int _snapshotSources;
    public int SnapshotChars { get { lock (_gate) return _snapshotChars; } }
    internal long EvictionVersion => Volatile.Read(ref _evictionVersion);

    public SixelSourceBudget(int maxChars = DefaultMaxChars, int maxSources = DefaultMaxSources)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSources);
        _maxChars = maxChars;
        _maxSources = maxSources;
    }

    /// <summary>Checks a complete incoming source set against immutable quotas without retention, eviction or decoder effects.</summary>
    internal bool FitsRetentionSet(int count, long chars) => count >= 0 && count <= _maxSources && chars >= 0 && chars <= _maxChars;

    public int RetainedChars { get { lock (_gate) return _retainedChars; } }
    public int Count { get { lock (_gate) return _sources.Count + _retiredSources.Count; } }

    public SixelSource Retain(string data)
    {
        var source = CreateProvisional(data);
        Commit(source);
        return source;
    }

    // Borrow the parser's already bounded payload for decoding without evicting
    // live snapshot data. Only an accepted placement commits persistent retention.
    internal SixelSource CreateProvisional(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new SixelSource(this) { Data = data.Length <= _maxChars ? data : null };
    }

    internal void Commit(SixelSource source)
    {
        lock (_gate)
        {
            ValidateSnapshotOwner(source);
            if (source.Node is not null || source.Data is not { } data) return;
            while ((_sources.Count + _retiredSources.Count >= _maxSources || _retainedChars > _maxChars - data.Length)
                && (_retiredSources.First ?? _sources.First) is { } oldest)
                Release(oldest.Value);
            source.Node = _sources.AddLast(source);
            _retainedChars += data.Length;
        }
    }

    internal bool TryPinSnapshot(IReadOnlyList<SixelSource> sources, out IDisposable? lease, HashSet<SixelSource>? expiredSources = null)
    {
        lease = null;
        lock (_gate)
        {
            var unique = sources.Distinct().ToArray();
            var available = new List<SixelSource>(unique.Length);
            int chars = _snapshotChars;
            int count = _snapshotSources;
            foreach (var source in unique)
            {
                ValidateSnapshotOwner(source);
                if (source.SnapshotPins > 0) { available.Add(source); continue; }
                if (source.Data is not { } data)
                {
                    if (expiredSources is null) return false;
                    expiredSources.Add(source);
                    continue;
                }
                available.Add(source);
                if (data.Length > _maxChars - chars || count >= _maxSources) return false;
                chars += data.Length;
                count++;
            }
            foreach (var source in available)
            {
                if (source.SnapshotPins++ == 0) source.SnapshotData = source.Data;
            }
            _snapshotChars = chars;
            _snapshotSources = count;
            if (available.Count > 0) lease = new SnapshotPins(this, available.ToArray());
            return true;
        }
    }

    private void ValidateSnapshotOwner(SixelSource source)
    {
        if (source.Owner != this) throw new ArgumentException("Source belongs to another budget.", nameof(source));
    }

    private void ReleaseSnapshot(SixelSource[] sources)
    {
        lock (_gate)
        {
            foreach (var source in sources)
            {
                if (--source.SnapshotPins != 0) continue;
                _snapshotChars -= source.SnapshotData?.Length ?? 0;
                _snapshotSources--;
                source.SnapshotData = null;
            }
        }
    }

    private sealed class SnapshotPins(SixelSourceBudget owner, SixelSource[] sources) : IDisposable
    {
        private SixelSourceBudget? _owner = owner;
        private SixelSource[]? _sources = sources;
        public void Dispose()
        {
            var released = Interlocked.Exchange(ref _sources, null);
            if (released is null) return;
            Interlocked.Exchange(ref _owner, null)?.ReleaseSnapshot(released);
        }
    }

    /// <summary>
    /// Moves a live, committed source to the newest end of the eviction order. A state import that keeps an owner the
    /// destination already had calls this as it commits each placement, so the sources end in the snapshot's order
    /// whether they were kept or newly committed.
    /// </summary>
    internal void MoveToNewest(SixelSource source)
    {
        lock (_gate)
        {
            if (source.Node is not { } node || node.List != _sources) return;
            _sources.Remove(node);
            _sources.AddLast(node);
        }
    }

    /// <summary>
    /// Whether <paramref name="source"/> is committed here and not retired: nothing that was retired with it is waiting
    /// to release it. A retired source can still have its text, until whatever retired it is disposed.
    /// </summary>
    internal bool IsLive(SixelSource source)
    {
        lock (_gate) return ReferenceEquals(source.Owner, this) && source.Node is { } node && node.List == _sources;
    }

    /// <summary>Tests: whether <paramref name="first"/> would be evicted before <paramref name="second"/> (both live and committed).</summary>
    internal bool IsOlderForTest(SixelSource first, SixelSource second)
    {
        lock (_gate)
        {
            for (LinkedListNode<SixelSource>? node = _sources.First; node is not null; node = node.Next)
            {
                if (ReferenceEquals(node.Value, first)) return true;
                if (ReferenceEquals(node.Value, second)) return false;
            }

            return false;
        }
    }

    internal void Retire(SixelSource source)
    {
        lock (_gate)
        {
            if (source.Node is not { } node || node.List != _sources) return;
            _sources.Remove(node);
            _retiredSources.AddLast(node);
        }
    }

    internal void Release(SixelSource source)
    {
        lock (_gate)
        {
            if (source.Node is not { } node) { source.Data = null; return; }
            _retainedChars -= source.Data?.Length ?? 0;
            source.Data = null;
            node.List?.Remove(node);
            source.Node = null;
            Interlocked.Increment(ref _evictionVersion);
        }
    }
}

/// <summary>An evictable source shared by placement metadata and deferred decoding.</summary>
public sealed class SixelSource : IDisposable
{
    private readonly SixelSourceBudget _owner;
    private string? _data;
    private string? _snapshotData;
    internal SixelSourceBudget Owner => _owner;
    internal int SnapshotPins { get; set; }
    internal string? SnapshotData { get => Volatile.Read(ref _snapshotData); set => Volatile.Write(ref _snapshotData, value); }
    public string? DecodeData => Data ?? SnapshotData;
    internal SixelSource(SixelSourceBudget owner) => _owner = owner;
    public string? Data { get => Volatile.Read(ref _data); internal set => Volatile.Write(ref _data, value); }
    internal LinkedListNode<SixelSource>? Node { get; set; }
    private volatile bool _releaseStarted;
    /// <summary>
    /// Set once a handle that is or wraps this source was queued for disposal or handed to its disposer, and never
    /// cleared: the source may be released at any time from then on, whether or not that handle is still reachable.
    /// </summary>
    internal bool ReleaseStarted { get => _releaseStarted; set => _releaseStarted = value; }
    internal void Retire() => _owner.Retire(this);
    public void Dispose() => _owner.Release(this);
}
