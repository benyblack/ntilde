using Ntilde.Replay;
using Ntilde.VT;
using Xunit;

namespace Ntilde.Tests.ReplayTests;

[Trait("Category", "Replay")]
public sealed class ColumnModeReplayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recorded_decisions_replay_at_the_original_byte_boundary(bool flight)
    {
        string path = Path.GetTempFileName();
        try
        {
            var live = new TerminalBuffer(80, 5);
            var parser = new AnsiParser(live);
            parser.RequestColumnResize = columns =>
            {
                if (columns != 132) return false;
                live.Resize(columns, 5);
                return true;
            };
            byte[][] output = ["old page\x1b[?3;40"u8.ToArray(), ";3;69hA\x1b[?3;69hB\x1b[?3lC"u8.ToArray()];

            var ring = flight ? new FlightRecordingBuffer(64 * 1024, 80, 5) : null;
            using (var recorder = flight ? null : new PtyRecorder(path, 80, 5))
            {
                foreach (byte[] chunk in output)
                {
                    int start = 0;
                    parser.ProcessBytes(chunk, (offset, decision) =>
                    {
                        if (offset > start)
                        {
                            var data = chunk[start..offset];
                            recorder?.RecordChunk(data, data.Length);
                            ring?.RecordChunk(data, data.Length);
                        }
                        start = offset;
                        if (decision is { } size)
                        {
                            recorder?.RecordResize(size.Columns, size.Rows, size.InitiallyAllowed);
                            ring?.RecordResize(size.Columns, size.Rows, size.InitiallyAllowed);
                        }
                    });
                }
            }
            ring?.ExportTo(path, "scripted");

            var (replay, replayed, decisions) = await ReadAsync(path);

            Assert.Equal(output.SelectMany(chunk => chunk), replayed);
            Assert.Equal(new RecordedColumnResize[] { new(132, 5, false), new(132, 5, true), new(80, 0, true) }, decisions);
            Assert.Equal((132, 5), (replay.Cols, replay.Rows));
            Assert.Equal((0, 2), (replay.CursorRow, replay.CursorCol));
            Assert.True(replay.Modes.IsLeftRightMarginMode); // Mode 69 follows mode 3 in the same CSI.
            Assert.StartsWith("BC", BufferSnapshot.Capture(replay).Lines[0], StringComparison.Ordinal);
            Assert.Equal(BufferSnapshot.Capture(live).Lines, BufferSnapshot.Capture(replay).Lines);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task A_flight_recording_cut_at_the_decision_preserves_the_new_width()
    {
        string path = Path.GetTempFileName();
        try
        {
            var ring = new FlightRecordingBuffer(75, 80, 5);
            var prefix = "the preceding CSI prefix is outside the retained flight recording cut\x1b[?40;3"u8.ToArray();
            ring.RecordChunk(prefix, prefix.Length);
            ring.RecordResize(132, 5, false);
            ring.RecordChunk("hA"u8.ToArray(), 2);
            Assert.True(ring.ExportTo(path, "scripted").TruncatedAtStart);

            var (replay, _, _) = await ReadAsync(path);
            Assert.Equal(132, replay.Cols);
            Assert.Equal((0, 1), (replay.CursorRow, replay.CursorCol));
            Assert.StartsWith("A", BufferSnapshot.Capture(replay).Lines[0], StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_flight_recording_cut_at_a_refusal_restores_the_open_gate(bool initiallyAllowed)
    {
        string path = Path.GetTempFileName();
        try
        {
            var ring = new FlightRecordingBuffer(75, 80, 5);
            var prefix = "the preceding CSI prefix is outside the retained flight recording cut\x1b[?40;3"u8.ToArray();
            ring.RecordChunk(prefix, prefix.Length);
            ring.RecordResize(132, 0, initiallyAllowed);
            ring.RecordChunk("hA"u8.ToArray(), 2);
            Assert.True(ring.ExportTo(path, "scripted").TruncatedAtStart);

            var (replay, _, decisions) = await ReadAsync(path);
            Assert.Equal(new RecordedColumnResize(132, 0, initiallyAllowed), Assert.Single(decisions));
            Assert.Equal(80, replay.Cols);
            Assert.True(replay.Modes.AllowsColumnModeSwitch);
            Assert.False(replay.Modes.Is132ColumnMode);
            Assert.Equal((0, 1), (replay.CursorRow, replay.CursorCol));
            Assert.StartsWith("A", BufferSnapshot.Capture(replay).Lines[0], StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tiny_flight_recording_trims_decisions_and_their_final_byte_together(bool newerOutput)
    {
        string path = Path.GetTempFileName();
        try
        {
            var ring = new FlightRecordingBuffer(1, 80, 5);
            var prefix = "\x1b[?40;3;3"u8.ToArray();
            ring.RecordChunk(prefix, prefix.Length);
            ring.RecordResize(132, 0, false);
            ring.RecordResize(132, 5, false);
            ring.RecordChunk("hA"u8.ToArray(), 2);
            if (newerOutput) ring.RecordChunk("B"u8.ToArray(), 1);
            var info = ring.ExportTo(path, "scripted");

            Assert.True(info.TruncatedAtStart);
            var (replay, bytes, decisions) = await ReadAsync(path);
            Assert.Equal(132, replay.Cols);
            Assert.Equal((0, 1), (replay.CursorRow, replay.CursorCol));
            Assert.Equal(newerOutput ? 0 : 2, decisions.Count);
            Assert.Equal(newerOutput ? "B"u8.ToArray() : "hA"u8.ToArray(), bytes);
            Assert.StartsWith(newerOutput ? "B" : "A", BufferSnapshot.Capture(replay).Lines[0], StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    private static async Task<(TerminalBuffer Buffer, List<byte> Bytes, List<RecordedColumnResize> Decisions)> ReadAsync(string path)
    {
        var buffer = new TerminalBuffer(80, 5);
        var parser = new AnsiParser(buffer);
        var bytes = new List<byte>();
        var decisions = new List<RecordedColumnResize>();
        await new ReplayRunner(path).RunWithResultAsync(data =>
        {
            bytes.AddRange(data);
            parser.ProcessBytes(data);
            return Task.CompletedTask;
        }, onResizeCallback: (cols, rows) =>
        {
            buffer.Resize(cols, rows);
            return Task.CompletedTask;
        }, options: new ReplayRunOptions
        {
            PlaybackMode = ReplayPlaybackMode.Virtual,
            OnColumnResize = decision =>
            {
                decisions.Add(decision);
                parser.QueueRecordedColumnResize(decision);
                return Task.CompletedTask;
            }
        }, ct: TestContext.Current.CancellationToken);
        return (buffer, bytes, decisions);
    }
}
