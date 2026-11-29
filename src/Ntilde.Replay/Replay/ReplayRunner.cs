using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ntilde.VT;

namespace Ntilde.Replay
{
    public enum ReplayPlaybackMode
    {
        Realtime,
        Virtual
    }

    public sealed class ReplayRunOptions
    {
        public ReplayPlaybackMode PlaybackMode { get; init; } = ReplayPlaybackMode.Virtual;
        /// <summary>Inclusive event boundary for seek fast-forward; null plays through the file.</summary>
        public long? StopAtTimeMs { get; init; }
        /// <summary>False when the caller has restored a snapshot with authoritative geometry.</summary>
        public bool ApplyHeaderResize { get; init; } = true;
        /// <summary>Resume strictly after this physical, one-based file line; zero reads from the start.</summary>
        public long StartAfterLineNumber { get; init; }
        /// <summary>
        /// Observes only data records skipped by a line checkpoint, to rebuild a caller-owned byte decoder.
        /// This does not apply terminal state, advance the clock, or count replayed events.
        /// </summary>
        public Action<byte[]>? OnSkippedData { get; init; }
        /// <summary>
        /// Runs after required-policy/metric validation, before other callbacks or seeks.
        /// The same selected reader remains open through preparation and data delivery.
        /// False declines the run without delivering events.
        /// </summary>
        public Func<CancellationToken, Task<bool>>? OnValidatedStart { get; init; }
        /// <summary>Prepares a policy-specific host from the validated header of the active reader.</summary>
        public Func<ReplayHeader?, CancellationToken, Task<bool>>? OnValidatedHeader { get; init; }
        /// <summary>Provide a recorded DECCOLM decision to the parser before it reads the CSI final.</summary>
        public Func<RecordedColumnResize, Task>? OnColumnResize { get; init; }
    }

    public sealed class ReplayRunResult
    {
        public bool Truncated { get; internal set; }
        public long LastGoodOffset { get; internal set; } = -1;
        public int EventsProcessed { get; internal set; }
    }

    public class ReplayRunner
    {
        private readonly string _filePath;
        private readonly TimeProvider _timeProvider;

        public ReplayRunner(string filePath) : this(filePath, TimeProvider.System)
        {
        }

        internal ReplayRunner(string filePath, TimeProvider timeProvider)
        {
            _filePath = filePath;
            _timeProvider = timeProvider;
        }

        public Task RunAsync(
            Func<byte[], Task> onDataCallback,
            Func<int, int, Task>? onResizeCallback = null,
            Func<string, Task>? onMarkerCallback = null,
            Func<string, Task>? onInputCallback = null,

            Func<ReplaySnapshot, Task>? onSnapshotCallback = null,
            Func<long, Task>? onTimeUpdate = null,
            bool realtime = false,
            long minTimeMs = 0,
            long fastForwardToMs = 0,
            double playbackSpeed = 1.0,
            long startOffsetBytes = 0,
            Func<ReplayHeader, Task>? onHeaderCallback = null,
            Func<float, float, Task>? onSixelCellSizeCallback = null,
            CancellationToken ct = default) =>
            RunAsync(new ReplayRunOptions { PlaybackMode = realtime ? ReplayPlaybackMode.Realtime : ReplayPlaybackMode.Virtual },
                onDataCallback, onResizeCallback, onMarkerCallback, onInputCallback, onSnapshotCallback, onTimeUpdate,
                minTimeMs, fastForwardToMs, playbackSpeed, startOffsetBytes, onHeaderCallback, onSixelCellSizeCallback, ct);

        /// <summary>Streams events with optional replay callbacks, including DECCOLM decisions.</summary>
        public async Task RunAsync(
            ReplayRunOptions options,
            Func<byte[], Task> onDataCallback,
            Func<int, int, Task>? onResizeCallback = null,
            Func<string, Task>? onMarkerCallback = null,
            Func<string, Task>? onInputCallback = null,
            Func<ReplaySnapshot, Task>? onSnapshotCallback = null,
            Func<long, Task>? onTimeUpdate = null,
            long minTimeMs = 0,
            long fastForwardToMs = 0,
            double playbackSpeed = 1.0,
            long startOffsetBytes = 0,
            Func<ReplayHeader, Task>? onHeaderCallback = null,
            Func<float, float, Task>? onSixelCellSizeCallback = null,
            CancellationToken ct = default)
        {
            _ = await RunWithResultAsync(
                onDataCallback,
                onResizeCallback,
                onMarkerCallback,
                onInputCallback,
                onSnapshotCallback,
                onTimeUpdate,
                options,
                minTimeMs,
                fastForwardToMs,
                playbackSpeed,
                startOffsetBytes,
                onHeaderCallback, onSixelCellSizeCallback, ct);
        }

        public async Task<ReplayRunResult> RunWithResultAsync(
            Func<byte[], Task> onDataCallback,
            Func<int, int, Task>? onResizeCallback = null,
            Func<string, Task>? onMarkerCallback = null,
            Func<string, Task>? onInputCallback = null,
            Func<ReplaySnapshot, Task>? onSnapshotCallback = null,
            Func<long, Task>? onTimeUpdate = null,
            ReplayRunOptions? options = null,
            long minTimeMs = 0,
            long fastForwardToMs = 0,
            double playbackSpeed = 1.0,
            long startOffsetBytes = 0,
            Func<ReplayHeader, Task>? onHeaderCallback = null,
            Func<float, float, Task>? onSixelCellSizeCallback = null,
            CancellationToken ct = default)
        {
            long startAfterLine = options?.StartAfterLineNumber ?? 0;
            ArgumentOutOfRangeException.ThrowIfNegative(startAfterLine);
            if (startAfterLine > 0 && startOffsetBytes > 0)
                throw new ArgumentException("A checkpoint line cannot be combined with a byte offset.", nameof(startOffsetBytes));

            if (!File.Exists(_filePath))
                throw new FileNotFoundException("Replay file not found", _filePath);

            var result = new ReplayRunResult();
            ReplayPlaybackMode playbackMode = options?.PlaybackMode ?? ReplayPlaybackMode.Virtual;

            using var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            long lineNumber = 1;
            string? line = await ReadLineOrEndAsync(reader, ct);
            while (line is not null && string.IsNullOrWhiteSpace(line))
            {
                line = await ReadLineOrEndAsync(reader, ct);
                lineNumber++;
            }
            if (line == null || ct.IsCancellationRequested) return result;

            ReplayHeader? header = ReadHeader(line);
            bool isV2 = header is not null;
            int sixelPolicy = header?.RequiredSixelRasterPolicy ?? 0;
            if (header is null && startAfterLine > 0)
            {
                ValidateLegacyRecordingStart(line);
            }

            try
            {
                if (options?.OnValidatedHeader is { } admit && !await admit(header, ct)) return result;
                if (ct.IsCancellationRequested) return result;
                if (options?.OnValidatedStart is { } prepare && !await prepare(ct)) return result;
                if (ct.IsCancellationRequested) return result;
                if (header is not null)
                {
                    if ((options?.ApplyHeaderResize ?? true) && onResizeCallback is not null) await onResizeCallback(header.Cols, header.Rows);
                    if (ct.IsCancellationRequested) return result;
                    if (onHeaderCallback is not null) await onHeaderCallback(header);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return result;
            }

            long lastOffset = -1;
            // If it's V2, we skip the first line (header).
            // If it's V1, we process the first line immediately.
            bool skipCurrentLine = isV2;

            if (startOffsetBytes > 0)
            {
                fs.Seek(startOffsetBytes, SeekOrigin.Begin);
                reader.DiscardBufferedData();
                line = await ReadLineOrEndAsync(reader, ct);
                skipCurrentLine = false; // We already skipped what we needed to via Seek
            }

            // A line checkpoint has an established clock even when its timestamp is zero.
            if ((minTimeMs > 0 || startAfterLine > 0) && startOffsetBytes == 0)
            {
                // If we have a minTime, we assume the caller has already set the state 
                // to what it was at minTimeMs (e.g. via snapshot).
                // So we should set lastOffset to minTimeMs to avoid huge initial delays.
                lastOffset = minTimeMs;
            }

            string? nextLine = await ReadLineOrEndAsync(reader, ct);
            while (line != null && !ct.IsCancellationRequested)
            {
                if (!skipCurrentLine && lineNumber <= startAfterLine &&
                    !string.IsNullOrWhiteSpace(line) && options?.OnSkippedData is { } onSkippedData)
                {
                    try
                    {
                        ObserveSkippedData(line, isV2, onSkippedData);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return result;
                    }
                }
                if (!skipCurrentLine && lineNumber > startAfterLine)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        bool isLastLine = nextLine == null;
                        try
                        {
                            if (IsPastStopTime(line, options?.StopAtTimeMs)) break;
                            ProcessedLine processedLine = isV2
                                ? await ProcessV2Line(line, onDataCallback, onResizeCallback, onMarkerCallback, onInputCallback, onSnapshotCallback, onSixelCellSizeCallback, options?.OnColumnResize, sixelPolicy,
                                    playbackMode, lastOffset, minTimeMs, fastForwardToMs, playbackSpeed, ct)
                                : await ProcessV1Line(line, onDataCallback, playbackMode, lastOffset, minTimeMs, fastForwardToMs, playbackSpeed, ct);

                            lastOffset = processedLine.LastOffsetMs;
                            if (processedLine.EventProcessed)
                            {
                                result.EventsProcessed++;
                                result.LastGoodOffset = lastOffset;
                            }
                            if (onTimeUpdate != null && !ct.IsCancellationRequested)
                            {
                                await onTimeUpdate(lastOffset);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            // A cancelled wait ends quietly, just like a cancelled read.
                            break;
                        }
                        catch (Exception ex) when (isLastLine && IsTailTruncationException(ex))
                        {
                            result.Truncated = true;
                            break;
                        }
                    }
                }
                skipCurrentLine = false;
                lineNumber++;
                line = nextLine;
                nextLine = await ReadLineOrEndAsync(reader, ct);
            }

            return result;
        }

        /// <summary>Supplies prefix bytes without replaying input, snapshots or other terminal events.</summary>
        private static void ObserveSkippedData(string line, bool isV2, Action<byte[]> onSkippedData)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (isV2 && (!root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "data"))
                return;
            if (root.TryGetProperty("d", out var data) && data.ValueKind == JsonValueKind.String && data.GetString() is { } encoded)
                onSkippedData(Convert.FromBase64String(encoded));
        }

        private static bool IsPastStopTime(string line, long? stopAtTimeMs)
        {
            if (stopAtTimeMs is not { } end) return false;
            using var document = JsonDocument.Parse(line);
            return document.RootElement.TryGetProperty("t", out var time) && time.TryGetInt64(out long offset) && offset > end;
        }

        /// <summary>A line resume may skip v1 records, but cannot bypass an unsupported recording header.</summary>
        private static void ValidateLegacyRecordingStart(string line)
        {
            using var first = JsonDocument.Parse(line);
            var root = first.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("t", out var time) || !time.TryGetInt64(out _) ||
                !root.TryGetProperty("d", out var data) || data.ValueKind != JsonValueKind.String)
                throw new JsonException("Unrecognized replay header or malformed legacy first record.");
        }

        /// <summary>
        /// Parses a supported header, or returns null for the legacy fallback. Required raster
        /// policies and ambiguous recognized type keys are rejected even before that fallback.
        /// </summary>
        public static ReplayHeader? ReadHeader(string line)
        {
            ReplayHeader? header;
            bool recognized = false;
            try
            {
                using var document = JsonDocument.Parse(line);
                recognized = IsRecognizedRecordingHeader(document.RootElement);
                ValidateRequiredSixelPolicy(document.RootElement);
                header = JsonSerializer.Deserialize(line, ReplayJsonContext.Default.ReplayHeader);
            }
            catch (JsonException ex)
            {
                if (recognized || HasRecognizedHeaderPrefix(line))
                    throw new InvalidDataException("Malformed recording header.", ex);
                return null;
            }
            if (!recognized || header is null) return null;
            var size = RecordingCellMetrics.FromOptional(header.SixelCellWidthPx, header.SixelCellHeightPx);
            ValidateSixelMetrics(header.RequiredSixelRasterPolicy, size);
            return header;
        }

        /// <summary>Recognizes complete root type tokens before a later JSON syntax failure, never nested/string lookalikes.</summary>
        private static bool HasRecognizedHeaderPrefix(string line)
        {
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(line), isFinalBlock: false, state: default);
            try
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
                bool typeValue = false;
                while (reader.Read())
                {
                    if (reader.CurrentDepth != 1) continue;
                    if (reader.TokenType == JsonTokenType.PropertyName)
                        typeValue = reader.ValueTextEquals("type");
                    else
                    {
                        if (typeValue && reader.TokenType == JsonTokenType.String &&
                            (reader.ValueTextEquals(ReplayHeader.TypeToken) || reader.ValueTextEquals(ReplayHeader.LegacyTypeToken)))
                            return true;
                        typeValue = false;
                    }
                }
            }
            catch (JsonException) { /* No recognized type occurred before the invalid prefix ended. */ }
            return false;
        }

        private static int ReadRecordingVersion(JsonElement root)
        {
            int version = 0;
            foreach (var property in root.EnumerateObject())
            {
                if (!property.NameEquals("v")) continue;
                if (version != 0 || property.Value.ValueKind != JsonValueKind.Number ||
                    !property.Value.TryGetInt32(out version) ||
                    version is not (ReplayHeader.LegacyLayoutVersion or ReplayHeader.NativeSixelLayoutVersion))
                    throw new InvalidDataException("The recording header has an unsupported or ambiguous version.");
            }
            if (version == 0)
                throw new InvalidDataException("The recording header is missing its version.");
            return version;
        }

        private static void ValidateRequiredSixelPolicy(JsonElement root)
        {
            if (!IsRecognizedRecordingHeader(root)) return;
            int required = ReadRecordingVersion(root) == ReplayHeader.NativeSixelLayoutVersion ? SixelRasterPolicy.PresenterNativeVersion : 0;
            bool seen = false;
            foreach (var property in root.EnumerateObject())
            {
                if (!property.NameEquals("required_sixel_raster")) continue;
                if (seen || property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int policy) ||
                    policy != required)
                    throw new InvalidDataException("The recording requires an unsupported or malformed SIXEL raster policy.");
                seen = true;
            }
            if (required != 0 && !seen) throw new InvalidDataException("The recording is missing its required SIXEL raster policy.");
        }

        internal static void ValidateSixelMetrics(int policy, RecordingCellMetrics? size)
        {
            SixelRasterPolicy.RequireSupported(policy);
            if (policy != 0 && size is not { WidthPx: >= 1, HeightPx: >= 1 })
                throw new InvalidDataException("Native SIXEL recordings require explicit cell metrics of at least one pixel.");
        }

        private static bool IsRecognizedRecordingHeader(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) return false;
            int typeCount = 0;
            bool recognized = false;
            foreach (var property in root.EnumerateObject())
            {
                if (!property.NameEquals("type")) continue;
                typeCount++;
                if (property.Value.ValueKind == JsonValueKind.String && ReplayHeader.IsKnownType(property.Value.GetString()))
                    recognized = true;
            }
            if (recognized && typeCount != 1)
                throw new InvalidDataException("The recording header contains duplicate type keys.");
            return recognized;
        }

        // The reads honour the token, but a cancelled run still ends the way it always has: quietly, with the result so
        // far. A cancelled read reads as the end of the file, and the loop's own cancellation check stops the run.
        private static async Task<string?> ReadLineOrEndAsync(StreamReader reader, CancellationToken ct)
        {
            try
            {
                return await reader.ReadLineAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
        }

        private readonly struct ProcessedLine
        {
            public ProcessedLine(long lastOffsetMs, bool eventProcessed)
            {
                LastOffsetMs = lastOffsetMs;
                EventProcessed = eventProcessed;
            }

            public long LastOffsetMs { get; }
            public bool EventProcessed { get; }
        }

        private async Task<ProcessedLine> ProcessV2Line(
            string line,
            Func<byte[], Task> onDataCallback,
            Func<int, int, Task>? onResizeCallback,
            Func<string, Task>? onMarkerCallback,
            Func<string, Task>? onInputCallback,
            Func<ReplaySnapshot, Task>? onSnapshotCallback,
            Func<float, float, Task>? onSixelCellSizeCallback,
            Func<RecordedColumnResize, Task>? onColumnResize,
            int sixelPolicy,
            ReplayPlaybackMode playbackMode,
            long lastOffset,
            long minTimeMs,
            long fastForwardToMs,
            double playbackSpeed,
            CancellationToken ct)
        {
            var ev = JsonSerializer.Deserialize(line, ReplayJsonContext.Default.ReplayEvent)
                     ?? throw new JsonException("Replay event line deserialized to null.");

            // SKIP logic: If event is strictly before minTimeMs, ignore it completely (unless it's a resize? No, caller handles state).
            if (ev.TimeOffsetMs < minTimeMs) return new ProcessedLine(lastOffset, eventProcessed: false);

            long updatedOffset = await AdvanceClockAsync(ev.TimeOffsetMs, playbackMode, lastOffset, fastForwardToMs, playbackSpeed, ct);

            ct.ThrowIfCancellationRequested();
            switch (ev.Type)
            {
                case "data":
                    if (!string.IsNullOrEmpty(ev.Data))
                    {
                        byte[] data = Convert.FromBase64String(ev.Data);
                        await onDataCallback(data);
                    }
                    break;
                case "sixelCellSize":
                    var cellSize = RecordingCellMetrics.FromOptional(ev.SixelCellWidthPx, ev.SixelCellHeightPx)
                        ?? throw new InvalidDataException("Missing recording SIXEL cell metrics.");
                    ValidateSixelMetrics(sixelPolicy, cellSize);
                    if (onSixelCellSizeCallback is not null) await onSixelCellSizeCallback(cellSize.WidthPx, cellSize.HeightPx);
                    break;
                case "resize":
                    if (ev.Cols is int cols && ev.Rows is int rows)
                    {
                        if (ev.ColumnModeInitiallyAllowed is bool allowed && onColumnResize is not null)
                            await onColumnResize(new RecordedColumnResize(cols, rows, allowed, ev.ColumnModeCsiParameters));
                        else if (onResizeCallback is not null && (rows > 0 || ev.ColumnModeInitiallyAllowed is null))
                            await onResizeCallback(cols, rows);
                    }
                    break;
                case "marker":
                    if (!string.IsNullOrEmpty(ev.MarkerName) && onMarkerCallback != null)
                    {
                        await onMarkerCallback(ev.MarkerName);
                    }
                    break;
                case "input":
                    if (onInputCallback != null)
                    {
                        string? input = string.IsNullOrEmpty(ev.Input) ? null : ev.Input;
                        if (!string.IsNullOrEmpty(ev.Data))
                        {
                            try
                            {
                                input = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(ev.Data));
                            }
                            catch (FormatException)
                            {
                                // Malformed Base64 retains the legacy input, if present.
                            }
                        }
                        // Delivery is outside decoding recovery: a callback failure must
                        // neither retry with legacy input nor count as successful processing.
                        if (input is not null)
                        {
                            await onInputCallback(input);
                        }
                    }
                    break;
                case "snapshot":
                    if (ev.Snapshot != null)
                    {
                        ValidateSnapshotCellLayout(ev.Snapshot);
                        ValidateSnapshotSixelPolicy(ev.Snapshot, sixelPolicy);
                        if (onSnapshotCallback != null)
                        {
                            await onSnapshotCallback(ev.Snapshot);
                        }
                    }
                    break;
            }

            return new ProcessedLine(updatedOffset, eventProcessed: true);
        }

        public static void ApplyHeaderMetrics(AnsiParser parser, ReplayHeader header) =>
            ApplyCellMetrics(parser, header.SixelCellWidthPx, header.SixelCellHeightPx);

        public static void ApplySnapshot(TerminalBuffer buffer, AnsiParser parser, ReplaySnapshot snapshot)
        {
            _ = RecordingCellMetrics.FromOptional(snapshot.SixelCellWidthPx, snapshot.SixelCellHeightPx);
            ValidateSnapshotSixelPolicy(snapshot, buffer.SixelRasterPolicyVersion);
            if (snapshot.State is { Version: TerminalStateSnapshot.CurrentVersion })
            {
                if (snapshot.State.Parser is null)
                    throw new InvalidOperationException("Invalid replay parser state: a complete snapshot requires a parser.");
                // Restore validates both halves before resizing or mutating either object.
                TerminalStateTransfer.Restore(buffer, parser, snapshot.State);
                if (snapshot.State.Parser.SixelCellWidthPx is null)
                    ApplyCellMetrics(parser, snapshot.SixelCellWidthPx, snapshot.SixelCellHeightPx);
                return;
            }
            TerminalBuffer.ValidateReplaySnapshot(snapshot);
            buffer.Resize(snapshot.Cols, snapshot.Rows);
            buffer.ApplySnapshot(snapshot);
            parser.RestoreOutputTail(default);
            ApplyCellMetrics(parser, snapshot.SixelCellWidthPx, snapshot.SixelCellHeightPx);
        }

        /// <summary>Checks that a checkpoint can be used by the selected recording policy.</summary>
        public static void ValidateSnapshotSixelPolicy(ReplaySnapshot snapshot, int policy)
        {
            if (snapshot.State is { } state) SixelRasterPolicy.RequireSupportedState(state);
            if ((snapshot.State?.RequiredSixelRasterPolicy ?? 0) != policy ||
                (policy != 0 && snapshot.State?.Version != TerminalStateSnapshot.CurrentVersion))
                throw new InvalidOperationException("The recording checkpoint has a different SIXEL raster policy.");
        }

        private static void ApplyCellMetrics(AnsiParser parser, float? width, float? height)
        {
            var size = RecordingCellMetrics.FromOptional(width, height);
            parser.SixelCellSizeOverride = size is null ? null : new SixelCellSize(size.WidthPx, size.HeightPx);
        }

        /// <summary>Validates optional cell metrics and layout metadata before a snapshot is used.</summary>
        public static void ValidateSnapshotCellLayout(ReplaySnapshot snapshot)
        {
            if (snapshot.State is { } state) SixelRasterPolicy.RequireSupportedState(state);
            _ = RecordingCellMetrics.FromOptional(snapshot.SixelCellWidthPx, snapshot.SixelCellHeightPx);
            bool hasAnyLayoutMetadata = snapshot.CellsSizeOf.HasValue || snapshot.CellsLayoutId != null;
            if (!hasAnyLayoutMetadata)
            {
                // Legacy recordings may not carry layout metadata.
                return;
            }

            int expectedSizeOf = Unsafe.SizeOf<TerminalCell>();
            string expectedLayoutId = TerminalCell.TerminalCellLayoutId;
            int? actualSizeOf = snapshot.CellsSizeOf;
            string? actualLayoutId = snapshot.CellsLayoutId;

            bool sizeMatches = actualSizeOf.HasValue && actualSizeOf.Value == expectedSizeOf;
            bool layoutMatches = string.Equals(actualLayoutId, expectedLayoutId, StringComparison.Ordinal);
            if (sizeMatches && layoutMatches)
            {
                return;
            }

            string actualSizeLabel = actualSizeOf.HasValue ? actualSizeOf.Value.ToString(CultureInfo.InvariantCulture) : "<missing>";
            string actualLayoutLabel = string.IsNullOrEmpty(actualLayoutId) ? "<missing>" : actualLayoutId;
            throw new InvalidDataException(
                $"cell layout mismatch: expected cells_sizeof={expectedSizeOf}, cells_layout_id={expectedLayoutId}; actual cells_sizeof={actualSizeLabel}, cells_layout_id={actualLayoutLabel}.");
        }

        private async Task<ProcessedLine> ProcessV1Line(
            string line,
            Func<byte[], Task> onDataCallback,
            ReplayPlaybackMode playbackMode,
            long lastOffset,
            long minTimeMs,
            long fastForwardToMs,
            double playbackSpeed,
            CancellationToken ct)
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Legacy replay line must be a JSON object.");
            }

            if (!root.TryGetProperty("t", out JsonElement timeElement) || !timeElement.TryGetInt64(out long timeMs))
            {
                throw new JsonException("Legacy replay line missing numeric 't' field.");
            }

            if (timeMs < minTimeMs)
            {
                return new ProcessedLine(lastOffset, eventProcessed: false);
            }

            if (!root.TryGetProperty("d", out JsonElement dataElement) || dataElement.ValueKind != JsonValueKind.String)
            {
                throw new JsonException("Legacy replay line missing string 'd' field.");
            }

            string dataBase64 = dataElement.GetString() ?? throw new JsonException("Legacy replay data field is null.");

            long updatedOffset = await AdvanceClockAsync(timeMs, playbackMode, lastOffset, fastForwardToMs, playbackSpeed, ct);
            ct.ThrowIfCancellationRequested();
            byte[] data = Convert.FromBase64String(dataBase64);
            await onDataCallback(data);
            return new ProcessedLine(updatedOffset, eventProcessed: true);
        }

        private async Task<long> AdvanceClockAsync(
            long eventOffsetMs,
            ReplayPlaybackMode playbackMode,
            long lastOffsetMs,
            long fastForwardToMs,
            double playbackSpeed,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (playbackMode == ReplayPlaybackMode.Virtual)
            {
                return eventOffsetMs;
            }

            bool isFastForwarding = eventOffsetMs < fastForwardToMs;
            if (isFastForwarding)
            {
                return eventOffsetMs;
            }

            if (lastOffsetMs == -1)
            {
                return eventOffsetMs;
            }

            long delay = eventOffsetMs - lastOffsetMs;
            if (delay > 0)
            {
                int outputDelay = (int)(delay / playbackSpeed);
                if (outputDelay > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(outputDelay), _timeProvider, ct);
                }
            }

            return eventOffsetMs;
        }

        private static bool IsTailTruncationException(Exception ex)
        {
            return ex is JsonException || ex is FormatException;
        }
    }
}
