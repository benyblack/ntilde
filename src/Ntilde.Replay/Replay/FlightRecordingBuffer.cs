using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Ntilde.VT;

namespace Ntilde.Replay
{
    /// <summary>Summary of a completed flight-recording export.</summary>
    public readonly struct FlightExportInfo
    {
        public FlightExportInfo(int eventCount, long firstEventMs, long lastEventMs, bool truncatedAtStart)
        {
            EventCount = eventCount;
            FirstEventMs = firstEventMs;
            LastEventMs = lastEventMs;
            TruncatedAtStart = truncatedAtStart;
        }

        /// <summary>Number of events written to the export file (output chunks + resizes + cell metrics).</summary>
        public int EventCount { get; }

        /// <summary>
        /// Timestamp of the first exported event, in milliseconds since flight recording
        /// was enabled. Timestamps inside the exported file are rebased so the first
        /// event is at t=0; this value locates the exported window on the session's
        /// recording timeline.
        /// </summary>
        public long FirstEventMs { get; }

        /// <summary>Timestamp of the last exported event, same timeline as <see cref="FirstEventMs"/>.</summary>
        public long LastEventMs { get; }

        /// <summary>True when the ring had already evicted older events; the export shows a suffix of the session.</summary>
        public bool TruncatedAtStart { get; }
    }

    /// <summary>
    /// Thread-safe bounded ring of recent raw PTY output and resize events — the
    /// "flight recorder" behind agent replay export. Retention is bounded by total
    /// payload bytes; when the budget is exceeded the oldest events are evicted.
    ///
    /// Privacy: this type has no input-event API by design. Agent-triggered exports
    /// must never contain typed input (passwords at prompts); replay rendering needs
    /// only output + resize. See docs/plans/2026-07-07-agent-host-a4-replay-design.md.
    ///
    /// The ring tracks the terminal geometry at the start of the retained window:
    /// when trimming evicts a resize event, the window-start geometry advances to that
    /// resize's dimensions, so an export is always self-consistent (the v2 header
    /// geometry equals the geometry in effect at the first retained event).
    /// </summary>
    public sealed class FlightRecordingBuffer
    {
        /// <summary>
        /// Fixed per-event bookkeeping charge against the byte budget, so payload-free
        /// events (resizes) cannot grow the ring without bound.
        /// </summary>
        public const int EntryOverheadBytes = 32;

        private readonly object _gate = new object();
        private readonly Queue<Entry> _entries = new Queue<Entry>();
        private readonly long _maxTotalBytes;
        private readonly Func<long> _clock;
        private readonly long _enabledAtMs;

        private long _retainedBytes;
        private int _windowStartCols;
        private int _windowStartRows;
        private bool _truncatedAtStart;
        private RecordingCellMetrics? _windowStartCellSize;
        private RecordingCellMetrics? _currentCellSize;

        /// <param name="maxTotalBytes">
        /// Retention budget: sum of payload bytes plus <see cref="EntryOverheadBytes"/>
        /// per event. Must be positive. The most recent event or DECCOLM decision and
        /// its following output are retained even if they exceed the budget.
        /// </param>
        /// <param name="initialCols">Terminal columns when recording starts.</param>
        /// <param name="initialRows">Terminal rows when recording starts.</param>
        /// <param name="clock">
        /// Monotonic millisecond clock (tests inject a fake). Defaults to
        /// <see cref="Environment.TickCount64"/>.
        /// </param>
        private readonly int _sixelRasterPolicy;

        public FlightRecordingBuffer(long maxTotalBytes, int initialCols, int initialRows, Func<long>? clock = null, RecordingCellMetrics? initialSixelCellSize = null, int sixelRasterPolicy = 0)
        {
            if (maxTotalBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), maxTotalBytes, "Retention budget must be positive.");
            if (initialCols <= 0) throw new ArgumentOutOfRangeException(nameof(initialCols), initialCols, "Columns must be positive.");
            if (initialRows <= 0) throw new ArgumentOutOfRangeException(nameof(initialRows), initialRows, "Rows must be positive.");

            _windowStartCellSize = RecordingCellMetrics.FromOptional(initialSixelCellSize?.WidthPx, initialSixelCellSize?.HeightPx);
            ReplayRunner.ValidateSixelMetrics(sixelRasterPolicy, _windowStartCellSize);
            _sixelRasterPolicy = sixelRasterPolicy;
            _currentCellSize = _windowStartCellSize;
            _maxTotalBytes = maxTotalBytes;
            _windowStartCols = initialCols;
            _windowStartRows = initialRows;
            _clock = clock ?? (static () => Environment.TickCount64);
            _enabledAtMs = _clock();
        }

        /// <summary>Records a raw output chunk. Safe to call from the PTY read loop.</summary>
        public void RecordChunk(byte[] data, int length)
        {
            ArgumentNullException.ThrowIfNull(data);
            if (length <= 0 || length > data.Length) return;

            byte[] copy = new byte[length];
            Array.Copy(data, copy, length);

            lock (_gate)
            {
                _entries.Enqueue(Entry.Chunk(NowMs(), copy));
                _retainedBytes += copy.Length + EntryOverheadBytes;
                TrimLocked();
            }
        }

        public void RecordSixelCellSize(float width, float height) => RecordSixelCellSize(new RecordingCellMetrics(width, height));

        public void RecordSixelCellSize(RecordingCellMetrics size)
        {
            ReplayRunner.ValidateSixelMetrics(_sixelRasterPolicy, size);
            lock (_gate)
            {
                if (_currentCellSize == size) return;
                _currentCellSize = size;
                _entries.Enqueue(Entry.Metrics(NowMs(), size));
                _retainedBytes += EntryOverheadBytes;
                TrimLocked();
            }
        }

        /// <summary>Records a terminal resize.</summary>
        public void RecordResize(int cols, int rows, bool? columnModeInitiallyAllowed = null, string? columnModeCsiParameters = null)
        {
            if (cols <= 0 || rows < 0 || (rows == 0 && columnModeInitiallyAllowed is null)) return;

            lock (_gate)
            {
                var entry = Entry.Resize(NowMs(), cols, rows, columnModeInitiallyAllowed, columnModeCsiParameters);
                _entries.Enqueue(entry);
                _retainedBytes += entry.RetentionBytes;
                TrimLocked();
            }
        }

        /// <summary>
        /// Writes the retained window to <paramref name="filePath"/> as a standard
        /// replay file. Event timestamps are rebased
        /// so the first retained event is at t=0. Concurrent writers keep recording;
        /// the export is a consistent point-in-time snapshot of the ring.
        /// Throws (IOException, UnauthorizedAccessException, …) when the target path
        /// is not writable.
        /// </summary>
        public FlightExportInfo ExportTo(string filePath, string shell) => CaptureExport(shell)(filePath);

        /// <summary>Freezes the retained window without I/O; the returned writer may run on another thread.</summary>
        public Func<string, FlightExportInfo> CaptureExport(string shell)
        {
            Entry[] entries;
            int cols;
            int rows;
            bool truncated;
            RecordingCellMetrics? cellSize;
            lock (_gate)
            {
                cellSize = _windowStartCellSize;
                entries = _entries.ToArray();
                cols = _windowStartCols;
                rows = _windowStartRows;
                truncated = _truncatedAtStart;
            }

            return filePath => WriteCapturedWindow(filePath, shell, entries, cols, rows, truncated, cellSize);
        }

        private FlightExportInfo WriteCapturedWindow(string filePath, string shell, Entry[] entries,
            int cols, int rows, bool truncated, RecordingCellMetrics? cellSize)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            using var writer = new StreamWriter(filePath, append: false);
            writer.WriteLine(JsonSerializer.Serialize(new ReplayHeader
            {
                Type = ReplayHeader.TypeToken,
                Version = _sixelRasterPolicy == 0 ? ReplayHeader.LegacyLayoutVersion : ReplayHeader.NativeSixelLayoutVersion,
                RequiredSixelRasterPolicy = _sixelRasterPolicy,
                Cols = cols,
                Rows = rows,
                Shell = shell ?? string.Empty,
                SixelCellWidthPx = cellSize?.WidthPx,
                SixelCellHeightPx = cellSize?.HeightPx
            }, ReplayJsonContext.Default.ReplayHeader));

            if (entries.Length == 0)
            {
                return new FlightExportInfo(eventCount: 0, firstEventMs: 0, lastEventMs: 0, truncatedAtStart: truncated);
            }

            long baseMs = entries[0].TimeMs;
            foreach (Entry entry in entries)
            {
                long rebased = entry.TimeMs - baseMs;
                ReplayEvent ev;
                if (entry.CellSize is { } size)
                    ev = new ReplayEvent { Type = "sixelCellSize", TimeOffsetMs = rebased, SixelCellWidthPx = size.WidthPx, SixelCellHeightPx = size.HeightPx };
                else if (entry.Payload is { } data)
                    ev = new ReplayEvent { Type = "data", TimeOffsetMs = rebased, Data = Convert.ToBase64String(data) };
                else
                    ev = new ReplayEvent
                    {
                        Type = "resize",
                        TimeOffsetMs = rebased,
                        Cols = entry.Cols,
                        Rows = entry.Rows,
                        ColumnModeInitiallyAllowed = entry.ColumnModeInitiallyAllowed,
                        ColumnModeCsiParameters = entry.ColumnModeCsiParameters
                    };
                writer.WriteLine(JsonSerializer.Serialize(ev, ReplayJsonContext.Default.ReplayEvent));
            }

            return new FlightExportInfo(
                eventCount: entries.Length,
                firstEventMs: entries[0].TimeMs,
                lastEventMs: entries[^1].TimeMs,
                truncatedAtStart: truncated);
        }

        /// <summary>Point-in-time view of the ring for tests and diagnostics.</summary>
        public FlightRecordingStats GetStats()
        {
            lock (_gate)
            {
                return new FlightRecordingStats(
                    eventCount: _entries.Count,
                    retainedBytes: _retainedBytes,
                    windowStartCols: _windowStartCols,
                    windowStartRows: _windowStartRows,
                    truncatedAtStart: _truncatedAtStart);
            }
        }

        private long NowMs()
        {
            long elapsed = _clock() - _enabledAtMs;
            return elapsed >= 0 ? elapsed : 0;
        }

        private void TrimLocked()
        {
            while (_entries.Count > 1 && _retainedBytes > _maxTotalBytes)
            {
                int groupLength = OldestGroupLengthLocked();
                if (groupLength == _entries.Count) return;
                for (int i = 0; i < groupLength; i++) EvictOldestLocked();
            }
        }

        private int OldestGroupLengthLocked()
        {
            if (_entries.Peek().ColumnModeInitiallyAllowed is null) return 1;

            // A DECCOLM decision precedes a data fragment starting with its CSI
            // final byte. Multiple parameters can share that byte. Keep the
            // decision(s) and fragment together so replay never prints it.
            int groupLength = 0;
            foreach (Entry entry in _entries)
            {
                groupLength++;
                if (entry.Payload is not null) break;
            }
            return groupLength;
        }

        private void EvictOldestLocked()
        {
            Entry evicted = _entries.Dequeue();
            _retainedBytes -= evicted.RetentionBytes;
            _truncatedAtStart = true;

            if (evicted.CellSize is { } size) _windowStartCellSize = size;
            else if (evicted.Payload == null && evicted.Rows > 0)
            {
                // Evicting a resize advances the geometry at the window start.
                _windowStartCols = evicted.Cols;
                _windowStartRows = evicted.Rows;
            }
        }

        private readonly struct Entry
        {
            private Entry(long timeMs, byte[]? payload, int cols, int rows, RecordingCellMetrics? cellSize = null,
                bool? columnModeInitiallyAllowed = null, string? columnModeCsiParameters = null)
            {
                CellSize = cellSize;
                ColumnModeInitiallyAllowed = columnModeInitiallyAllowed;
                ColumnModeCsiParameters = columnModeCsiParameters;
                TimeMs = timeMs;
                Payload = payload;
                Cols = cols;
                Rows = rows;
            }

            public static Entry Chunk(long timeMs, byte[] payload) => new Entry(timeMs, payload, 0, 0);

            public static Entry Resize(long timeMs, int cols, int rows, bool? columnModeInitiallyAllowed, string? columnModeCsiParameters) =>
                new Entry(timeMs, null, cols, rows, columnModeInitiallyAllowed: columnModeInitiallyAllowed,
                    columnModeCsiParameters: columnModeCsiParameters);

            public bool? ColumnModeInitiallyAllowed { get; }

            public string? ColumnModeCsiParameters { get; }

            public long RetentionBytes => EntryOverheadBytes + (Payload?.LongLength ?? 0) +
                (ColumnModeCsiParameters?.Length ?? 0) * sizeof(char);

            public RecordingCellMetrics? CellSize { get; }

            public static Entry Metrics(long timeMs, RecordingCellMetrics size) => new(timeMs, null, 0, 0, size);

            public long TimeMs { get; }

            /// <summary>Raw output bytes; null for resize entries.</summary>
            public byte[]? Payload { get; }

            public int Cols { get; }

            public int Rows { get; }
        }
    }

    /// <summary>Snapshot of <see cref="FlightRecordingBuffer"/> internals for tests and diagnostics.</summary>
    public readonly struct FlightRecordingStats
    {
        public FlightRecordingStats(int eventCount, long retainedBytes, int windowStartCols, int windowStartRows, bool truncatedAtStart)
        {
            EventCount = eventCount;
            RetainedBytes = retainedBytes;
            WindowStartCols = windowStartCols;
            WindowStartRows = windowStartRows;
            TruncatedAtStart = truncatedAtStart;
        }

        public int EventCount { get; }
        public long RetainedBytes { get; }
        public int WindowStartCols { get; }
        public int WindowStartRows { get; }
        public bool TruncatedAtStart { get; }
    }
}
