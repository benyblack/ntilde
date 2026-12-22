using System;
using System.Collections.Generic;
using Ntilde.VT.Storage;
using System.Diagnostics;

namespace Ntilde.VT
{
    public partial class TerminalBuffer
    {
        private int _batchWriteDepth;
        private bool _batchInvalidatePending;
        private long _cursorSuppressedUntilUtcTicks;
        private long _cursorSuppressionBlockedUntilUtcTicks;
        private static readonly TimeSpan _maxSyncDuration = TimeSpan.FromMilliseconds(200);

        // Live render-snapshot state: the row-diff baseline (_lastSnapshot*, _hasSnapshotState),
        // the built-row cache (_cachedRenderRow*) and the reused palette (_cachedAnsiPalette).
        // It records what the live renderer last drew, so only live-mode captures touch it;
        // isolated captures (RenderSnapshotRequest.Isolated) build everything fresh.
        //
        // Live captures write it under _liveSnapshotStateGate as well as the read lock. The read
        // lock is shared, so it alone would let two captures write these arrays at once, and a
        // torn cache entry serves one row's cells for another. There is one live renderer per
        // buffer, so the gate is uncontended in practice; it is what keeps a stray second
        // live-mode caller from corrupting the state rather than merely confusing the diff. The
        // screen-switch resets of _hasSnapshotState run under the write lock, which already
        // excludes every reader, so they do not take it.
        private readonly object _liveSnapshotStateGate = new();
        private int[] _lastSnapshotAbsRows = Array.Empty<int>();
        private long[] _lastSnapshotRowIds = Array.Empty<long>();
        private byte[] _lastSnapshotLineSizes = Array.Empty<byte>();
        private uint[] _lastSnapshotRowRevisions = Array.Empty<uint>();
        private string?[] _lastSnapshotBidiPrefixes = Array.Empty<string?>();
        private RenderCellSnapshot[][] _lastSnapshotRowCells = Array.Empty<RenderCellSnapshot[]>();
        private long[] _cachedRenderRowIds = Array.Empty<long>();
        private uint[] _cachedRenderRowRevisions = Array.Empty<uint>();
        private int[] _cachedRenderRowCols = Array.Empty<int>();
        private RenderCellSnapshot[][] _cachedRenderRowCells = Array.Empty<RenderCellSnapshot[]>();
        private bool[] _cachedRenderRowContainsBlink = Array.Empty<bool>();
        private int _lastSnapshotCols = -1;
        private int _lastSnapshotThemeEpoch;
        private bool _hasSnapshotState;
        // Bumped by UpdateThemeColors. Scrollback rows are otherwise treated as immutable
        // (revision 0), so both the paged-row cell snapshots and every render-side cache keyed
        // by the snapshot revision would keep serving pre-switch colors forever.
        private int _renderThemeEpoch;
        private TermColor[]? _cachedAnsiPalette;

        public bool IsSynchronizedOutput => _isSynchronizedOutput;
        public long CursorSuppressedUntilUtcTicks => _cursorSuppressedUntilUtcTicks;

        internal void ExtendCursorSuppression_NoLock(TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero)
            {
                return;
            }

            long now = DateTime.UtcNow.Ticks;
            if (_cursorSuppressionBlockedUntilUtcTicks > now)
            {
                // Cursor suppression is currently immune due to recent user input
                return;
            }

            long suppressUntilTicks = now + duration.Ticks;
            if (suppressUntilTicks > _cursorSuppressedUntilUtcTicks)
            {
                _cursorSuppressedUntilUtcTicks = suppressUntilTicks;
            }
        }

        public void ClearCursorSuppression()
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                _cursorSuppressedUntilUtcTicks = 0;
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
        }

        public void BlockCursorSuppression(TimeSpan duration)
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                _cursorSuppressedUntilUtcTicks = 0; // Clear any active suppression immediately
                long blockUntilTicks = DateTime.UtcNow.Add(duration).Ticks;
                if (blockUntilTicks > _cursorSuppressionBlockedUntilUtcTicks)
                {
                    _cursorSuppressionBlockedUntilUtcTicks = blockUntilTicks;
                }
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
        }

        /// <summary>
        /// Acquires a read lock only if this thread does not already hold one. <see cref="Lock"/>
        /// is a non-recursive <see cref="System.Threading.ReaderWriterLockSlim"/>, so re-entering
        /// would throw.
        /// </summary>
        /// <returns>
        /// <c>true</c> if this call acquired the read lock (the caller owns it and must release it),
        /// <c>false</c> if a read or write lock was already held (the caller acquired nothing and
        /// must NOT release it). Pass the result to <see cref="ExitReadLockIfNeeded"/>; treating a
        /// <c>false</c> return as "locked" double-unlocks or releases an outer caller's lock.
        /// </returns>
        private bool EnterReadLockIfNeeded()
        {
            if (Lock.IsWriteLockHeld || Lock.IsReadLockHeld) return false;
            Lock.EnterReadLock();
            return true;
        }

        private static void ExitReadLockIfNeeded(System.Threading.ReaderWriterLockSlim rwLock, bool lockTaken)
        {
            if (lockTaken) rwLock.ExitReadLock();
        }

        /// <summary>
        /// Acquires a write lock only if this thread does not already hold one. Only the *write*
        /// lock is checked: if the current thread holds a <b>read</b> lock, this throws
        /// <see cref="System.Threading.LockRecursionException"/> (the non-recursive
        /// <see cref="System.Threading.ReaderWriterLockSlim"/> does not support upgrading a read
        /// lock to a write lock) — it does not return <c>false</c>.
        /// </summary>
        /// <returns>
        /// <c>true</c> if this call acquired the write lock (the caller must release it via
        /// <see cref="ExitWriteLockIfNeeded"/>), <c>false</c> if the write lock was already held
        /// (the caller acquired nothing and must NOT release it).
        /// </returns>
        // S7133 wants a lock released in the method that took it. This helper exists to take the
        // lock *for* its caller, which releases it through ExitWriteLockIfNeeded - the pattern
        // every write path in the buffer uses - so the rule's premise does not hold here.
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Critical Bug", "S7133:Locks should be released within the same method",
            Justification = "Acquires on behalf of the caller, which releases via ExitWriteLockIfNeeded.")]
        private bool EnterWriteLockIfNeeded()
        {
            if (Lock.IsWriteLockHeld) return false;
            AcquireWriteLock();
            return true;
        }

        private static void ExitWriteLockIfNeeded(System.Threading.ReaderWriterLockSlim rwLock, bool lockTaken)
        {
            if (lockTaken) rwLock.ExitWriteLock();
        }

        /// <summary>
        /// Set by the host to bracket a write-lock wait that has to block: called on the waiting
        /// thread before it blocks, and the scope it returns is disposed once the wait is over.
        /// <c>null</c>, or a <c>null</c> scope, leaves the wait as the thread would make it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A thread waiting for the write lock is a <i>waiting writer</i>, and
        /// <see cref="System.Threading.ReaderWriterLockSlim"/> admits no new reader while there is
        /// one. On a Win32 UI thread the wait dispatches sent messages, so a WM_PAINT delivered
        /// during it ran TerminalView.Render on top of the waiting frame, and Render's read lock
        /// queued behind that same frame - which could not resume until Render returned. Ntilde.App
        /// sets this to make that wait dispatch nothing. The policy and its native wait belong to
        /// the host; what the buffer owns is that every blocking write wait passes through here
        /// (<see cref="AcquireWriteLock"/>, WriteLockReentrancyTests).
        /// </para>
        /// <para>
        /// Only the write side has this. A waiting reader keeps nobody out, so whatever a read
        /// wait dispatches can still take either lock once the current writer finishes.
        /// </para>
        /// </remarks>
        public static Func<IDisposable?>? BlockingWriteWaitScope { get; set; }

        /// <summary>
        /// Takes the write lock. Every write-lock acquisition in the buffer goes through here, so
        /// that a wait which has to block runs inside <see cref="BlockingWriteWaitScope"/>.
        /// </summary>
        private void AcquireWriteLock()
        {
            // Uncontended there is nothing to wait for, so the host need not be involved: a zero
            // timeout returns before the lock spins or blocks on its event.
            if (Lock.TryEnterWriteLock(0)) return;

            var waitScope = BlockingWriteWaitScope?.Invoke();
            try
            {
                Lock.EnterWriteLock();
            }
            finally
            {
                waitScope?.Dispose();
            }
        }

        /// <summary>
        /// The longest a batch writer gives way to readers already waiting before it takes the write lock regardless
        /// (#658). Internal for the tests that need a limit no runner's scheduling can reach.
        /// </summary>
        internal TimeSpan ReaderHandoffLimit { get; init; } = TimeSpan.FromMilliseconds(2);

        public void EnterBatchWrite()
        {
            LetWaitingReadersIn();
            AcquireWriteLock();
            _batchWriteDepth++;
        }

        /// <summary>
        /// Gives way to readers already waiting before a batch takes the write lock (#658).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The parser takes a batch per chunk of output, back to back during a flood, and
        /// <see cref="System.Threading.ReaderWriterLockSlim"/> does not hand a released lock to a waiting reader: the
        /// next batch re-took it before the woken render thread ran, and rendering got about one frame in five. Once
        /// the waiting readers are in, the batch queues for the lock as before; a waiting writer then admits no new
        /// reader, so the handoff costs the batch one snapshot's read, not a stream of them.
        /// </para>
        /// <para>
        /// Only <see cref="System.Threading.Thread.Yield"/>, which dispatches nothing. A batch can run on the UI thread
        /// (a resize, the replay window), where a wait or a sleep could pump the messages that once deadlocked this lock
        /// (see <see cref="BlockingWriteWaitScope"/>). Bounded by <see cref="ReaderHandoffLimit"/>, so a reader that
        /// cannot get in - another writer holds the lock - costs the batch that long, not a hang.
        /// </para>
        /// </remarks>
        private void LetWaitingReadersIn()
        {
            // No check for a write lock this thread already holds: the lock is not recursive, so AcquireWriteLock
            // throws for a nested batch whatever happens here.
            if (Lock.WaitingReadCount == 0)
            {
                return;
            }

            long started = Stopwatch.GetTimestamp();
            while (Lock.WaitingReadCount > 0 && Stopwatch.GetElapsedTime(started) < ReaderHandoffLimit)
            {
                System.Threading.Thread.Yield();
            }
        }

        public void ExitBatchWrite()
        {
            if (!Lock.IsWriteLockHeld || _batchWriteDepth <= 0)
            {
                throw new InvalidOperationException("ExitBatchWrite called without an active batch write lock.");
            }

            _batchWriteDepth--;
            bool shouldFlushInvalidate = _batchWriteDepth == 0 && _batchInvalidatePending;
            if (_batchWriteDepth == 0)
            {
                _batchInvalidatePending = false;
            }

            Lock.ExitWriteLock();

            if (shouldFlushInvalidate)
            {
                Invalidate();
            }
        }

        public void BeginSync()
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                _isSynchronizedOutput = true;
                _lastSyncStart = DateTime.UtcNow;
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
        }

        public void EndSync()
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                if (!_isSynchronizedOutput) return;
                _isSynchronizedOutput = false;
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }

            // Trigger deferred invalidation immediately
            OnInvalidate?.Invoke();
        }

        public void FlushSynchronizedOutputTimeout()
        {
            bool shouldInvalidate = false;
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                if (_isSynchronizedOutput &&
                    (DateTime.UtcNow - _lastSyncStart) > _maxSyncDuration)
                {
                    _isSynchronizedOutput = false;
                    shouldInvalidate = true;
                }
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }

            if (shouldInvalidate)
            {
                OnInvalidate?.Invoke();
            }
        }

        public void Invalidate()
        {
            // Defer all invalidation while a parser batch holds the write lock.
            if (_batchWriteDepth > 0)
            {
                _batchInvalidatePending = true;
                return;
            }

            // If synchronized, check for timeout safety
            if (_isSynchronizedOutput)
            {
                if ((DateTime.UtcNow - _lastSyncStart) > _maxSyncDuration)
                {
                    // Timeout exceeded, force flush
                    EndSync();
                }
                else
                {
                    // Defer invalidation
                    return;
                }
            }

            OnInvalidate?.Invoke();
        }

        /// <summary>
        /// Copies the visible rows, cursor, theme and images out under the read lock. A live-mode
        /// request (the default) also diffs against the previous live capture and reports what
        /// changed in <see cref="TerminalRenderSnapshot.DirtySpans"/>; that mode is for the live
        /// renderer alone. Every other caller sets <see cref="RenderSnapshotRequest.Isolated"/>.
        /// </summary>
        public TerminalRenderSnapshot CaptureRenderSnapshot(RenderSnapshotRequest req, out long readLockMs)
        {
            TryCaptureRenderSnapshot(req, Timeout.Infinite, out TerminalRenderSnapshot snapshot, out readLockMs);
            return snapshot;
        }

        /// <summary>
        /// <see cref="CaptureRenderSnapshot"/> for a caller that would rather have no picture than wait: false, with
        /// nothing to dispose, when a writer still holds the buffer after <paramref name="lockWaitMs"/>.
        /// </summary>
        public bool TryCaptureRenderSnapshot(RenderSnapshotRequest req, int lockWaitMs, out TerminalRenderSnapshot snapshot, out long readLockMs)
        {
            int viewportRows = Math.Max(0, req.ViewportRows);
            int viewportCols = Math.Max(0, req.ViewportCols);
            int totalLines = 0;
            int bufferRows, bufferCols;
            int absDisplayStart = 0;
            int cursorRow = 0;
            int cursorCol = 0;
            CursorStyle cursorStyle;
            bool cursorStyleIsDefault;
            bool cursorVisible;
            bool cursorBlinkEnabled;
            bool synchronizedOutput;
            RenderThemeSnapshot theme = default;
            var rowsData = viewportRows > 0 ? new PooledArray<RenderRowSnapshot>(System.Buffers.ArrayPool<RenderRowSnapshot>.Shared.Rent(viewportRows), viewportRows) : PooledArray<RenderRowSnapshot>.Empty;
            PooledArray<RenderImageSnapshot> images = PooledArray<RenderImageSnapshot>.Empty;
            PooledArray<DirtySpan> dirtySpans = PooledArray<DirtySpan>.Empty;

            IDisposable? imageSourceLease = null;
            PooledArray<SelectionRowSnapshot> selectionRows = PooledArray<SelectionRowSnapshot>.Empty;
            PooledArray<SearchHighlightSnapshot> searchHighlights = PooledArray<SearchHighlightSnapshot>.Empty;
            long rowsEpoch;
            try
            {
                var lockSw = Stopwatch.StartNew();
                if (!Lock.TryEnterReadLock(lockWaitMs))
                {
                    rowsData.Dispose();
                    readLockMs = lockSw.ElapsedMilliseconds;
                    snapshot = default;
                    return false;
                }

                try
                {
                    rowsEpoch = ContentEpoch; // of the rows captured below: an import needs the write lock
                    bufferRows = Rows;
                    bufferCols = Cols;
                    totalLines = InternalTotalLines;
                    absDisplayStart = Math.Max(0, totalLines - viewportRows - req.ScrollOffset);
                    cursorRow = _cursorRow;
                    cursorCol = _cursorCol;
                    cursorStyle = Modes.CursorStyle;
                    cursorStyleIsDefault = Modes.CursorStyleIsDefault;
                    cursorVisible = Modes.IsCursorVisible;
                    cursorBlinkEnabled = Modes.IsCursorBlinkEnabled;
                    synchronizedOutput = _isSynchronizedOutput;

                    var visibleImages = GetVisibleImagesSnapshot(absDisplayStart, viewportRows,
                        req.NativeSixelProjection, req.OmitImages, viewportCols);
                    if (visibleImages.Count > 0)
                    {
                        imageSourceLease = PinSnapshotImageSources(visibleImages, req.SnapshotSessionId);
                        var imgArray = System.Buffers.ArrayPool<RenderImageSnapshot>.Shared.Rent(visibleImages.Count);
                        visibleImages.CopyTo(imgArray, 0);
                        images = new PooledArray<RenderImageSnapshot>(imgArray, visibleImages.Count);
                    }

                    if (req.Isolated)
                    {
                        // A palette of its own: the shared one belongs to the live path, and a live
                        // frame keeps drawing with it after releasing the read lock.
                        theme = CreateRenderThemeSnapshot_NoLock(new TermColor[256]);
                        dirtySpans = CaptureIsolatedRows_NoLock(rowsData, absDisplayStart, viewportRows, viewportCols, req.IncludeUnmarkedBidiContext);
                    }
                    else
                    {
                        lock (_liveSnapshotStateGate)
                        {
                            theme = CreateRenderThemeSnapshot_NoLock(_cachedAnsiPalette ??= new TermColor[256]);
                            dirtySpans = CaptureLiveRows_NoLock(rowsData, absDisplayStart, viewportRows, viewportCols, req.IncludeUnmarkedBidiContext);
                        }
                    }

                }
                finally
                {
                    Lock.ExitReadLock();
                    lockSw.Stop();
                    readLockMs = lockSw.ElapsedMilliseconds;
                }

                // A selection made on rows a state import has since replaced names other text now: it is not drawn,
                // as it is not copied (SelectionState.ContentEpoch). Judged against the epoch the rows were captured at, not
                // the buffer's now: an import may have come since, and a selection made after it is for the new rows.
                SelectionState? selection = req.Selection is { } made && made.IsCurrentFor(rowsEpoch) ? made : null;
                selectionRows = BuildSelectionRows(selection, absDisplayStart, viewportRows, viewportCols, rowsData.Array, req.SelectionRelativeToViewport);
                searchHighlights = BuildSearchHighlights(req.SearchMatches, req.ActiveSearchIndex, absDisplayStart, viewportRows, viewportCols, rowsData.Array);

                snapshot = new TerminalRenderSnapshot
                {
                    ViewportRows = viewportRows,
                    ViewportCols = viewportCols,
                    BufferRows = bufferRows,
                    BufferCols = bufferCols,
                    TotalLines = totalLines,
                    AbsDisplayStart = absDisplayStart,
                    ScrollOffset = req.ScrollOffset,
                    CursorRow = cursorRow,
                    CursorCol = cursorCol,
                    CursorStyle = cursorStyle,
                    CursorStyleIsDefault = cursorStyleIsDefault,
                    CursorVisible = cursorVisible,
                    CursorBlinkEnabled = cursorBlinkEnabled,
                    IsSynchronizedOutput = synchronizedOutput,
                    Theme = theme,
                    DirtySpans = dirtySpans,
                    RowsData = rowsData,
                    Images = images,
                    ImageSourceLease = imageSourceLease,
                    SelectionRows = selectionRows,
                    SearchHighlights = searchHighlights
                };
                return true;
            }
            catch
            {
                imageSourceLease?.Dispose();
                rowsData.Dispose();
                images.Dispose();
                dirtySpans.Dispose();
                selectionRows.Dispose();
                searchHighlights.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Live-mode rows: built through the render-row cache and diffed against the previous live
        /// capture, which this capture then replaces as the baseline. Caller holds the read lock and
        /// <see cref="_liveSnapshotStateGate"/>.
        /// </summary>
        private PooledArray<DirtySpan> CaptureLiveRows_NoLock(PooledArray<RenderRowSnapshot> rowsData, int absDisplayStart, int viewportRows, int viewportCols, bool includeUnmarkedBidi)
        {
            int themeEpoch = _renderThemeEpoch;
            bool themeEpochChanged = _hasSnapshotState && _lastSnapshotThemeEpoch != themeEpoch;

            EnsureSnapshotStateCapacity_NoLock(viewportRows);

            var dirtyList = new List<DirtySpan>(Math.Max(8, viewportRows * 2));

            string? bidiPrefix = BidiIsolatesBeforeRow(absDisplayStart);
            for (int r = 0; r < viewportRows; r++)
            {
                int absRow = absDisplayStart + r;
                var row = GetRowAbsolute(absRow);
                RenderRowSnapshot rowSnapshot;
                long rowId = 0;
                uint rowRevision = 0;

                if (row != null)
                {
                    var (cells, containsBlink) = GetOrBuildCachedRenderRowCells_NoLock(r, row, viewportCols);
                    rowSnapshot = new RenderRowSnapshot
                    {
                        AbsRow = absRow,
                        Revision = row.Revision,
                        Cols = viewportCols,
                        Cells = cells,
                        ContainsBlink = containsBlink,
                        RowId = row.Id,
                        LineSize = row.LineSize,
                        BufferCols = Cols
                    };
                    rowId = rowSnapshot.RowId;
                    rowRevision = rowSnapshot.Revision;
                }
                else if (!_isAltScreen && absRow < _scrollback.Count)
                {
                    // Scrollback row (paged)
                    long absRowId = PagedRowId_NoLock(absRow);
                    var (cells, containsBlink) = GetOrBuildCachedPagedRenderRowCells_NoLock(r, absRow, absRowId, viewportCols, PagedRenderRevision);
                    rowSnapshot = new RenderRowSnapshot
                    {
                        AbsRow = absRow,
                        // Scrollback row content is immutable, but a theme switch rewrites
                        // the stored default colors (UpdateThemeColors). The combined theme/sizing
                        // revision invalidates the paged-row snapshot cache and render-side caches.
                        Revision = PagedRenderRevision,
                        Cols = viewportCols,
                        Cells = cells,
                        ContainsBlink = containsBlink,
                        RowId = absRowId,
                        LineSize = _scrollback.GetLineSize(absRow),
                        BufferCols = Cols
                    };
                    rowId = rowSnapshot.RowId;
                    rowRevision = rowSnapshot.Revision;
                }
                else
                {
                    rowSnapshot = new RenderRowSnapshot
                    {
                        AbsRow = absRow,
                        Revision = 0,
                        Cols = 0,
                        Cells = Array.Empty<RenderCellSnapshot>(),
                        RowId = 0
                    };
                    _cachedRenderRowIds[r] = 0;
                    _cachedRenderRowRevisions[r] = 0;
                    _cachedRenderRowCols[r] = 0;
                    _cachedRenderRowCells[r] = Array.Empty<RenderCellSnapshot>();
                    _cachedRenderRowContainsBlink[r] = false;
                }

                if (viewportRows > 0 && rowsData.Array != null)
                {
                    rowSnapshot = MarkBidiIsolates(rowSnapshot, bidiPrefix, includeUnmarkedBidi);
                    rowsData.Array[r] = rowSnapshot;
                }
                bidiPrefix = BidiIsolatesAfterRow(absRow, bidiPrefix);

                bool fullRowDirty = !_hasSnapshotState ||
                                    _lastSnapshotCols != viewportCols ||
                                    _lastSnapshotAbsRows[r] != absRow ||
                                    _lastSnapshotRowIds[r] != rowId ||
                                    _lastSnapshotBidiPrefixes[r] != rowSnapshot.BidiIsolatePrefix ||
                                    // A line-attribute change re-lays the whole row out, whatever its cell diff says.
                                    _lastSnapshotLineSizes[r] != (byte)rowSnapshot.LineSize ||
                                    // A theme switch recolors cells in place; the span-diff
                                    // would compare against pre-switch snapshots and miss
                                    // recolored regions, so re-render every row once.
                                    themeEpochChanged;

                if (rowSnapshot.Cols > 0 && viewportCols > 0)
                {
                    if (fullRowDirty)
                    {
                        dirtyList.Add(new DirtySpan
                        {
                            Row = r,
                            ColStart = 0,
                            ColEnd = viewportCols
                        });
                    }
                    else if (_lastSnapshotRowRevisions[r] != rowRevision)
                    {
                        AppendChangedSpansForRow_NoLock(r, rowSnapshot.Cells, viewportCols, dirtyList);
                        if (dirtyList.Count == 0 || dirtyList[^1].Row != r)
                        {
                            // Revision changed but cell diff produced no spans. Be conservative.
                            dirtyList.Add(new DirtySpan
                            {
                                Row = r,
                                ColStart = 0,
                                ColEnd = viewportCols
                            });
                        }
                    }
                }

                _lastSnapshotAbsRows[r] = absRow;
                _lastSnapshotRowIds[r] = rowId;
                _lastSnapshotLineSizes[r] = (byte)rowSnapshot.LineSize;
                _lastSnapshotRowRevisions[r] = rowRevision;
                _lastSnapshotBidiPrefixes[r] = rowSnapshot.BidiIsolatePrefix;
                _lastSnapshotRowCells[r] = rowSnapshot.Cells;
            }

            _lastSnapshotCols = viewportCols;
            _lastSnapshotThemeEpoch = themeEpoch;
            _hasSnapshotState = true;
            return NormalizeDirtySpans(dirtyList, viewportRows, viewportCols);
        }

        /// <summary>
        /// Isolated-mode rows (<see cref="RenderSnapshotRequest.Isolated"/>): every row built fresh
        /// and reported fully dirty, which is what the live path reports on its first capture, when
        /// it has no baseline either. Reads buffer state only, so it can run beside a live capture
        /// under the shared read lock. Caller holds the read lock.
        /// </summary>
        private PooledArray<DirtySpan> CaptureIsolatedRows_NoLock(PooledArray<RenderRowSnapshot> rowsData, int absDisplayStart, int viewportRows, int viewportCols, bool includeUnmarkedBidi)
        {
            var dirtyList = new List<DirtySpan>(Math.Max(8, viewportRows));

            string? bidiPrefix = BidiIsolatesBeforeRow(absDisplayStart);
            for (int r = 0; r < viewportRows; r++)
            {
                int absRow = absDisplayStart + r;
                var row = GetRowAbsolute(absRow);
                RenderRowSnapshot rowSnapshot;

                if (row != null)
                {
                    var cells = viewportCols > 0 ? new RenderCellSnapshot[viewportCols] : Array.Empty<RenderCellSnapshot>();
                    bool containsBlink = PopulateRenderCellsFromRow_NoLock(row, viewportCols, cells);
                    rowSnapshot = new RenderRowSnapshot
                    {
                        AbsRow = absRow,
                        Revision = row.Revision,
                        Cols = viewportCols,
                        Cells = cells,
                        ContainsBlink = containsBlink,
                        RowId = row.Id,
                        LineSize = row.LineSize,
                        BufferCols = Cols
                    };
                }
                else if (!_isAltScreen && absRow < _scrollback.Count)
                {
                    // Same id and combined revision the live path stamps on a paged row, so a
                    // caller's own row-picture cache keys it the same way.
                    var cells = BuildPagedRenderRowCells_NoLock(absRow, viewportCols, out bool containsBlink);
                    rowSnapshot = new RenderRowSnapshot
                    {
                        AbsRow = absRow,
                        Revision = PagedRenderRevision,
                        Cols = viewportCols,
                        Cells = cells,
                        ContainsBlink = containsBlink,
                        RowId = PagedRowId_NoLock(absRow),
                        LineSize = _scrollback.GetLineSize(absRow),
                        BufferCols = Cols
                    };
                }
                else
                {
                    rowSnapshot = new RenderRowSnapshot
                    {
                        AbsRow = absRow,
                        Revision = 0,
                        Cols = 0,
                        Cells = Array.Empty<RenderCellSnapshot>(),
                        RowId = 0
                    };
                }

                if (rowsData.Array != null)
                {
                    rowSnapshot = MarkBidiIsolates(rowSnapshot, bidiPrefix, includeUnmarkedBidi);
                    rowsData.Array[r] = rowSnapshot;
                }
                bidiPrefix = BidiIsolatesAfterRow(absRow, bidiPrefix);

                if (rowSnapshot.Cols > 0 && viewportCols > 0)
                {
                    dirtyList.Add(new DirtySpan
                    {
                        Row = r,
                        ColStart = 0,
                        ColEnd = viewportCols
                    });
                }
            }

            return NormalizeDirtySpans(dirtyList, viewportRows, viewportCols);
        }

        /// <summary>
        /// Fills <paramref name="palette"/> (256 entries) from the current theme and wraps it. The
        /// live path passes its one reused array, to avoid a per-frame allocation; isolated
        /// captures pass a fresh one.
        /// </summary>
        private RenderThemeSnapshot CreateRenderThemeSnapshot_NoLock(TermColor[] palette)
        {
            var theme = PresentedRenderTheme();
            bool reverseVideo = Modes.IsReverseVideo;
            Span<ulong> masks = stackalloc ulong[4] { 0, 0, 0, 0 };
            var overrides = _runtimeColors.Current;
            for (int i = 0; i < palette.Length; i++)
            {
                palette[i] = GetPaletteColor(i);
                if (overrides.Palette[i].HasValue) masks[i / 64] |= 1UL << (i % 64);
            }
            return new RenderThemeSnapshot
            {
                Foreground = theme.Foreground,
                Background = theme.Background,
                CursorColor = theme.CursorColor,
                AnsiPalette = palette,
                // Under DECSCNM the presented defaults trade places, and each flag follows its color.
                HasForegroundOverride = reverseVideo ? overrides.Background.HasValue : overrides.Foreground.HasValue,
                HasBackgroundOverride = reverseVideo ? overrides.Foreground.HasValue : overrides.Background.HasValue,
                HasCursorOverride = overrides.Cursor.HasValue,
                HasSelectionBackgroundOverride = overrides.SelectionBackground.HasValue,
                HasSelectionForegroundOverride = overrides.SelectionForeground.HasValue,
                SelectionBackground = theme.SelectionBackground,
                SelectionForeground = theme.SelectionForeground,
                PaletteOverrides = new PaletteOverrideMask(masks[0], masks[1], masks[2], masks[3]),
                IsReverseVideo = reverseVideo,
                Source = theme
            };
        }

        private void EnsureSnapshotStateCapacity_NoLock(int viewportRows)
        {
            if (_lastSnapshotAbsRows.Length >= viewportRows)
            {
                return;
            }

            int newLen = Math.Max(viewportRows, Math.Max(64, _lastSnapshotAbsRows.Length == 0 ? 64 : _lastSnapshotAbsRows.Length * 2));
            Array.Resize(ref _lastSnapshotAbsRows, newLen);
            Array.Resize(ref _lastSnapshotRowIds, newLen);
            Array.Resize(ref _lastSnapshotLineSizes, newLen);
            Array.Resize(ref _lastSnapshotRowRevisions, newLen);
            Array.Resize(ref _lastSnapshotBidiPrefixes, newLen);
            Array.Resize(ref _lastSnapshotRowCells, newLen);
            Array.Resize(ref _cachedRenderRowIds, newLen);
            Array.Resize(ref _cachedRenderRowRevisions, newLen);
            Array.Resize(ref _cachedRenderRowCols, newLen);
            Array.Resize(ref _cachedRenderRowCells, newLen);
            Array.Resize(ref _cachedRenderRowContainsBlink, newLen);
        }

        private (RenderCellSnapshot[] Cells, bool ContainsBlink) GetOrBuildCachedRenderRowCells_NoLock(int rowIndex, TerminalRow row, int viewportCols)
        {
            if (viewportCols <= 0)
            {
                return (Array.Empty<RenderCellSnapshot>(), false);
            }

            RenderCellSnapshot[]? cachedCells = _cachedRenderRowCells[rowIndex];
            if (cachedCells != null &&
                cachedCells.Length == viewportCols &&
                _cachedRenderRowIds[rowIndex] == row.Id &&
                _cachedRenderRowRevisions[rowIndex] == row.Revision &&
                _cachedRenderRowCols[rowIndex] == viewportCols)
            {
                return (cachedCells, _cachedRenderRowContainsBlink[rowIndex]);
            }

            var rebuiltCells = new RenderCellSnapshot[viewportCols];
            bool containsBlink = PopulateRenderCellsFromRow_NoLock(row, viewportCols, rebuiltCells);

            _cachedRenderRowIds[rowIndex] = row.Id;
            _cachedRenderRowRevisions[rowIndex] = row.Revision;
            _cachedRenderRowCols[rowIndex] = viewportCols;
            _cachedRenderRowCells[rowIndex] = rebuiltCells;
            _cachedRenderRowContainsBlink[rowIndex] = containsBlink;
            return (rebuiltCells, containsBlink);
        }

        private void AppendChangedSpansForRow_NoLock(int rowIndex, RenderCellSnapshot[] currentCells, int viewportCols, List<DirtySpan> dirtySpans)
        {
            int cols = Math.Max(0, Math.Min(viewportCols, currentCells.Length));
            if (cols == 0)
            {
                return;
            }

            RenderCellSnapshot[] previousCells = _lastSnapshotRowCells[rowIndex] ?? Array.Empty<RenderCellSnapshot>();
            int previousCols = previousCells.Length;

            int spanStart = -1;
            for (int c = 0; c < cols; c++)
            {
                bool isChanged = c >= previousCols || !RenderCellEquals(previousCells[c], currentCells[c]);
                if (isChanged)
                {
                    if (spanStart < 0)
                    {
                        spanStart = c;
                    }
                }
                else if (spanStart >= 0)
                {
                    dirtySpans.Add(new DirtySpan
                    {
                        Row = rowIndex,
                        ColStart = spanStart,
                        ColEnd = c
                    });
                    spanStart = -1;
                }
            }

            if (spanStart >= 0)
            {
                dirtySpans.Add(new DirtySpan
                {
                    Row = rowIndex,
                    ColStart = spanStart,
                    ColEnd = cols
                });
            }
        }

        private static bool RenderCellEquals(in RenderCellSnapshot a, in RenderCellSnapshot b)
        {
            return a.Character == b.Character &&
                   a.Text == b.Text &&
                   Equals(a.TextSizing, b.TextSizing) &&
                   a.Foreground.Equals(b.Foreground) &&
                   a.Background.Equals(b.Background) &&
                   a.IsInverse == b.IsInverse &&
                   a.IsBold == b.IsBold &&
                   a.IsDefaultForeground == b.IsDefaultForeground &&
                   a.IsDefaultBackground == b.IsDefaultBackground &&
                   a.IsWide == b.IsWide &&
                   a.IsWideContinuation == b.IsWideContinuation &&
                   a.IsHidden == b.IsHidden &&
                   a.IsFaint == b.IsFaint &&
                   a.IsItalic == b.IsItalic &&
                   a.IsUnderline == b.IsUnderline &&
                   Equals(a.Underline, b.Underline) &&
                   a.IsBlink == b.IsBlink &&
                   a.IsStrikethrough == b.IsStrikethrough &&
                   a.FgIndex == b.FgIndex &&
                   a.BgIndex == b.BgIndex;
        }

        private static PooledArray<DirtySpan> NormalizeDirtySpans(List<DirtySpan> spans, int viewportRows, int viewportCols)
        {
            if (spans.Count == 0 || viewportRows <= 0 || viewportCols <= 0)
            {
                return PooledArray<DirtySpan>.Empty;
            }

            spans.Sort(static (a, b) =>
            {
                int rowCmp = a.Row.CompareTo(b.Row);
                if (rowCmp != 0) return rowCmp;

                int startCmp = a.ColStart.CompareTo(b.ColStart);
                if (startCmp != 0) return startCmp;

                return a.ColEnd.CompareTo(b.ColEnd);
            });

            var normalized = new List<DirtySpan>(spans.Count);
            for (int i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                int row = Math.Clamp(span.Row, 0, viewportRows - 1);
                int colStart = Math.Clamp(span.ColStart, 0, viewportCols);
                int colEnd = Math.Clamp(span.ColEnd, 0, viewportCols);
                if (colEnd <= colStart)
                {
                    continue;
                }

                if (normalized.Count == 0)
                {
                    normalized.Add(new DirtySpan
                    {
                        Row = row,
                        ColStart = colStart,
                        ColEnd = colEnd
                    });
                    continue;
                }

                int lastIdx = normalized.Count - 1;
                DirtySpan last = normalized[lastIdx];
                if (last.Row == row && last.ColEnd >= colStart)
                {
                    normalized[lastIdx] = new DirtySpan
                    {
                        Row = last.Row,
                        ColStart = last.ColStart,
                        ColEnd = Math.Max(last.ColEnd, colEnd)
                    };
                }
                else
                {
                    normalized.Add(new DirtySpan
                    {
                        Row = row,
                        ColStart = colStart,
                        ColEnd = colEnd
                    });
                }
            }

            if (normalized.Count > 0)
            {
                var arr = System.Buffers.ArrayPool<DirtySpan>.Shared.Rent(normalized.Count);
                normalized.CopyTo(arr, 0);
                return new PooledArray<DirtySpan>(arr, normalized.Count);
            }
            return PooledArray<DirtySpan>.Empty;
        }

        private static PooledArray<SelectionRowSnapshot> BuildSelectionRows(SelectionState? selection, int absDisplayStart, int viewportRows, int viewportCols, RenderRowSnapshot[]? rows, bool relativeToViewport)
        {
            if (selection == null || !selection.IsActive || viewportRows <= 0 || viewportCols <= 0)
            {
                return PooledArray<SelectionRowSnapshot>.Empty;
            }

            var list = new List<SelectionRowSnapshot>();
            int absEnd = absDisplayStart + viewportRows;
            for (int absRow = absDisplayStart; absRow < absEnd; absRow++)
            {
                int rowColumns = OverlayColumns(rows, absRow - absDisplayStart, viewportCols);
                var (isSelected, colStart, colEnd) = selection.GetSelectionRangeForRow(relativeToViewport ? absRow - absDisplayStart : absRow, rowColumns);
                if (!isSelected)
                {
                    continue;
                }

                int clampedStart = Math.Clamp(colStart, 0, rowColumns - 1);
                int clampedEnd = Math.Clamp(colEnd, 0, rowColumns - 1);
                if (clampedEnd < clampedStart)
                {
                    continue;
                }

                list.Add(new SelectionRowSnapshot
                {
                    AbsRow = absRow,
                    ColStart = clampedStart,
                    ColEnd = clampedEnd
                });
            }

            if (list.Count > 0)
            {
                var arr = System.Buffers.ArrayPool<SelectionRowSnapshot>.Shared.Rent(list.Count);
                list.CopyTo(arr, 0);
                return new PooledArray<SelectionRowSnapshot>(arr, list.Count);
            }
            return PooledArray<SelectionRowSnapshot>.Empty;
        }

        private readonly record struct SearchInterval(int Start, int End);
        private static readonly IComparer<SearchInterval> SearchIntervalOrder =
            Comparer<SearchInterval>.Create(static (left, right) => left.Start.CompareTo(right.Start));

        private static PooledArray<SearchHighlightSnapshot> BuildSearchHighlights(IReadOnlyList<SearchMatch>? matches,
            int activeSearchIndex, int absDisplayStart, int viewportRows, int viewportCols, RenderRowSnapshot[]? rows)
        {
            if (matches == null || matches.Count == 0 || viewportRows <= 0 || viewportCols <= 0)
                return PooledArray<SearchHighlightSnapshot>.Empty;
            int absEnd = absDisplayStart + viewportRows;
            Dictionary<int, List<SearchInterval>>? inactive = null;
            var active = new List<SearchHighlightSnapshot>();
            var bounds = new SearchHighlightBounds(absDisplayStart, absEnd, viewportCols, rows);
            for (int i = 0; i < matches.Count; i++)
                AddVisibleSearchSpans(matches[i], i == activeSearchIndex, bounds, active, ref inactive);
            var list = new List<SearchHighlightSnapshot>();
            AppendInactiveSearchHighlights(inactive, list);
            list.AddRange(active);
            // The renderer walks rows once; active spans paint last within each row.
            list.Sort(static (left, right) =>
            {
                int order = left.AbsRow.CompareTo(right.AbsRow);
                if (order != 0) return order;
                order = left.IsActive.CompareTo(right.IsActive);
                return order != 0 ? order : left.StartCol.CompareTo(right.StartCol);
            });
            if (list.Count == 0) return PooledArray<SearchHighlightSnapshot>.Empty;
            var array = System.Buffers.ArrayPool<SearchHighlightSnapshot>.Shared.Rent(list.Count);
            list.CopyTo(array, 0);
            return new PooledArray<SearchHighlightSnapshot>(array, list.Count);
        }

        private static int OverlayColumns(RenderRowSnapshot[]? rows, int index, int viewportColumns) =>
            rows?[index].BidiLayoutCells?.Length ?? viewportColumns;

        private readonly record struct SearchHighlightBounds(int FirstRow, int EndRow, int Columns, RenderRowSnapshot[]? Rows);

        private static void AddVisibleSearchSpans(SearchMatch match, bool isActive, SearchHighlightBounds bounds,
            List<SearchHighlightSnapshot> active, ref Dictionary<int, List<SearchInterval>>? inactive)
        {
            for (int index = match.FirstSpanAtOrAfter(bounds.FirstRow); index < match.SpanCount; index++)
            {
                var span = match.GetSpan(index);
                if (span.AbsRow >= bounds.EndRow) break;
                int columns = OverlayColumns(bounds.Rows, span.AbsRow - bounds.FirstRow, bounds.Columns);
                int start = Math.Max(0, span.StartCol), end = Math.Min(columns - 1, span.EndCol);
                if (end < start) continue;
                if (isActive)
                    active.Add(new SearchHighlightSnapshot { AbsRow = span.AbsRow, StartCol = start, EndCol = end, IsActive = true });
                else
                {
                    inactive ??= new Dictionary<int, List<SearchInterval>>();
                    if (!inactive.TryGetValue(span.AbsRow, out var intervals))
                    {
                        intervals = new List<SearchInterval>();
                        inactive.Add(span.AbsRow, intervals);
                    }
                    MergeSearchInterval(intervals, start, end);
                }
            }
        }

        private static void AppendInactiveSearchHighlights(Dictionary<int, List<SearchInterval>>? inactive,
            List<SearchHighlightSnapshot> output)
        {
            if (inactive == null) return;
            foreach (var row in inactive)
                foreach (var interval in row.Value)
                    output.Add(new SearchHighlightSnapshot { AbsRow = row.Key, StartCol = interval.Start, EndCol = interval.End });
        }

        private static void MergeSearchInterval(List<SearchInterval> intervals, int start, int end)
        {
            int index = intervals.BinarySearch(new SearchInterval(start, end), SearchIntervalOrder);
            if (index < 0) index = ~index;
            if (index > 0 && intervals[index - 1].End >= start - 1) index--;
            while (index < intervals.Count && intervals[index].Start <= end + 1)
            {
                start = Math.Min(start, intervals[index].Start);
                end = Math.Max(end, intervals[index].End);
                intervals.RemoveAt(index);
            }
            intervals.Insert(index, new SearchInterval(start, end));
        }

        /// <summary>
        /// Snapshot id of the paged history row at <paramref name="absRow"/>: its eviction-stable
        /// absolute position, mapped onto the negative numbers. A live <see cref="TerminalRow.Id"/>
        /// is always positive and 0 is the "no row here" id the draw path skips, so a history row
        /// can carry neither. The oldest row of a history that has evicted nothing used to get 0
        /// and was never drawn.
        /// </summary>
        private long PagedRowId_NoLock(int absRow) => -(_scrollback.TotalRowsEvicted + absRow) - 1;

        private (RenderCellSnapshot[] Cells, bool ContainsBlink) GetOrBuildCachedPagedRenderRowCells_NoLock(int rowIndex, int absRow, long rowId, int viewportCols, uint revision)
        {
            if (viewportCols <= 0)
            {
                return (Array.Empty<RenderCellSnapshot>(), false);
            }

            RenderCellSnapshot[]? cachedCells = _cachedRenderRowCells[rowIndex];
            if (cachedCells != null &&
                cachedCells.Length == viewportCols &&
                _cachedRenderRowIds[rowIndex] == rowId &&
                _cachedRenderRowRevisions[rowIndex] == revision &&
                _cachedRenderRowCols[rowIndex] == viewportCols)
            {
                return (cachedCells, _cachedRenderRowContainsBlink[rowIndex]);
            }

            // Sizing edits can mutate retained rows; their dedicated revision invalidates both cell and picture caches.
            var rebuiltCells = BuildPagedRenderRowCells_NoLock(absRow, viewportCols, out bool containsBlink);

            _cachedRenderRowIds[rowIndex] = rowId;
            _cachedRenderRowRevisions[rowIndex] = revision;
            _cachedRenderRowCols[rowIndex] = viewportCols;
            _cachedRenderRowCells[rowIndex] = rebuiltCells;
            _cachedRenderRowContainsBlink[rowIndex] = containsBlink;

            return (rebuiltCells, containsBlink);
        }

        private RenderCellSnapshot[] BuildPagedRenderRowCells_NoLock(int absRow, int viewportCols, out bool containsBlink)
        {
            containsBlink = false;
            if (viewportCols <= 0)
            {
                return Array.Empty<RenderCellSnapshot>();
            }

            var rebuiltCells = new RenderCellSnapshot[viewportCols];
            var sourceCells = _scrollback.GetRow(absRow);
            int copyLen = Math.Min(sourceCells.Length, viewportCols);

            // Paged scrollback carries a per-row extended-text side table; this build path used to
            // hard-code Text = null, so any grapheme wider than one UTF-16 code unit - emoji, most
            // CJK with combining marks, flags - was *rendered* as its first code unit the moment
            // the line scrolled off screen. Selection and copy were fixed earlier (#95 gap 1) by
            // teaching GetGraphemeAbsolute about the same table; this is the drawing half (#164
            // item 4). Fetched once per row rather than per cell.
            var extendedText = _scrollback.GetExtendedTextMap(absRow);
            var underlines = _scrollback.GetUnderlineMap(absRow);
            var sizing = _scrollback.GetTextSizingMap(absRow);

            for (int c = 0; c < viewportCols; c++)
            {
                if (c < copyLen)
                {
                    var cell = sourceCells[c];
                    containsBlink |= cell.IsBlink && !cell.IsHidden;
                    string? graphemeText = null;
                    if (cell.HasExtendedText) extendedText?.TryGet(c, out graphemeText);
                    // A Unicode placeholder draws no glyph of its own: its image, if any, is added by AppendPlaceholderImages.
                    bool placeholder = KittyPlaceholders.IsPlaceholder(graphemeText);
                    rebuiltCells[c] = new RenderCellSnapshot
                    {
                        Character = placeholder ? ' ' : cell.Character,
                        TextSizing = ReadSizingMap(sizing, c),
                        Text = placeholder ? null : graphemeText,
                        Foreground = cell.Foreground,
                        Background = cell.Background,
                        IsInverse = cell.IsInverse,
                        IsBold = cell.IsBold,
                        IsDefaultForeground = cell.IsDefaultForeground,
                        IsDefaultBackground = cell.IsDefaultBackground,
                        IsWide = cell.IsWide,
                        IsWideContinuation = cell.IsWideContinuation,
                        IsHidden = cell.IsHidden,
                        IsFaint = cell.IsFaint,
                        IsItalic = cell.IsItalic,
                        IsUnderline = cell.IsUnderline,
                        Underline = underlines != null && underlines.TryGet(c, out CellUnderline? underline)
                            ? underline
                            : null,
                        IsBlink = cell.IsBlink,
                        IsStrikethrough = cell.IsStrikethrough,
                        FgIndex = cell.FgIndex,
                        BgIndex = cell.BgIndex
                    };
                }
                else
                {
                    rebuiltCells[c] = new RenderCellSnapshot
                    {
                        Character = ' ',
                        Foreground = Theme.Foreground,
                        Background = Theme.Background,
                        IsDefaultForeground = true,
                        IsDefaultBackground = true
                    };
                }
            }

            return rebuiltCells;
        }
    }
}
