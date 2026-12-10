using Ntilde.VT;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Ntilde.Benchmarks
{
    /// <summary>
    /// Headless counterpart of the throughput axis in <c>docs/perf/2026-12-leaders-comparison.md</c>: feeds a payload
    /// from <c>scripts/perf/gen_workloads.py</c> through the parser and buffer the way the mux daemon does (120×40,
    /// 10,000 lines of history, <c>ProcessBytes</c> in pty-sized chunks) and reports MiB/s. No pty, IPC or rendering,
    /// so the figure is the ceiling of the VT write path alone.
    /// </summary>
    /// <remarks>
    /// Each payload also prints a checksum of the final buffer's exported state (<see cref="TerminalBuffer.ExportState(int, bool)"/>,
    /// all of history included, images and clock readings left out) and of the rows a prompt click reaches. Two
    /// builds that print the same checksum left the buffer in the same state, which is how a write-path optimisation
    /// is checked against the path it replaces.
    /// </remarks>
    internal static class ThroughputHarness
    {
        private const int Cols = 120;
        private const int Rows = 40;
        private const int History = 10_000;

        public static int Run(string[] args)
        {
            int reps = 5;
            int chunk = 4096;
            var files = new System.Collections.Generic.List<string>();
            bool valid = true;
            for (int i = 0; i < args.Length && valid; i++)
            {
                if (args[i] == "--reps") valid = TryReadPositive(args, ++i, out reps);
                else if (args[i] == "--chunk") valid = TryReadPositive(args, ++i, out chunk);
                else files.Add(args[i]);
            }

            if (!valid || files.Count == 0)
            {
                Console.Error.WriteLine("usage: --throughput [--reps N] [--chunk BYTES] <payload>...");
                return 2;
            }

            Console.WriteLine($"grid {Cols}x{Rows}, history {History}, chunk {chunk}, reps {reps}");
            Console.WriteLine($"{"payload",-24} {"MiB",7} {"median MiB/s",13} {"min",8} {"max",8}  checksum");
            foreach (string file in files)
            {
                byte[] payload = File.ReadAllBytes(file);
                var rates = new double[reps];
                ulong checksum = 0;

                // One untimed pass, so that no payload is measured on cold code.
                Feed(payload, chunk, out _);
                for (int rep = 0; rep < reps; rep++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    var sw = Stopwatch.StartNew();
                    TerminalBuffer buffer = Feed(payload, chunk, out _);
                    sw.Stop();
                    rates[rep] = payload.Length / (1024.0 * 1024.0) / sw.Elapsed.TotalSeconds;
                    ulong sum = Checksum(buffer);
                    if (rep > 0 && sum != checksum) throw new InvalidOperationException($"{file}: the buffer differs between repetitions.");
                    checksum = sum;
                }

                Array.Sort(rates);
                // Of an even count, the mean of the middle two: the upper one alone would flatter the build.
                double median = reps % 2 == 1 ? rates[reps / 2] : (rates[reps / 2 - 1] + rates[reps / 2]) / 2;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{Path.GetFileName(file),-24} {payload.Length / (1024.0 * 1024.0),7:F1} {median,13:F1} {rates[0],8:F1} {rates[^1],8:F1}  {checksum:x16}"));
            }

            return 0;
        }

        /// <summary>Reads a count that has to be at least one: no repetitions leave nothing to report, and a chunk of no bytes never gets through the payload.</summary>
        private static bool TryReadPositive(string[] args, int index, out int value)
        {
            value = 0;
            return index < args.Length
                && int.TryParse(args[index], NumberStyles.None, CultureInfo.InvariantCulture, out value)
                && value > 0;
        }

        private static TerminalBuffer Feed(byte[] payload, int chunk, out AnsiParser parser)
        {
            var buffer = new TerminalBuffer(Cols, Rows) { MaxHistory = History };
            parser = new AnsiParser(buffer);
            ReadOnlySpan<byte> rest = payload;
            while (!rest.IsEmpty)
            {
                int take = Math.Min(chunk, rest.Length);
                parser.ProcessBytes(rest[..take]);
                rest = rest[take..];
            }

            return buffer;
        }

        private static ulong Checksum(TerminalBuffer buffer)
        {
            // The exported state is the one view of a buffer that carries everything a later read, resize or attach
            // can see: the cells of history and screen with their side tables, and each row's wrap bit, line size and
            // written and wrapped extents, which reflow reads and no cell shows.
            //
            // Less what a clock decides, which differs from one run to the next: whether synchronized output is on
            // (it ends by itself after a while) and when it began, and images, since a Kitty animation exports how
            // long its frame has been up. Text is what this harness measures.
            TerminalStateSnapshot state = buffer.ExportState(int.MaxValue, includeImages: false);
            state.IsSynchronizedOutput = false;
            state.LastSyncStartUtcTicks = 0;
            var hash = new Fnv1a();
            foreach (byte b in TerminalStateSerializer.ToBytes(state)) hash.Add(b);

            // Not in the export: which rows a click reaches the shell's prompt on (OSC 133 click_events), and as which
            // row it is reported. A write moves that.
            for (int row = 0; row < buffer.Rows; row++)
            {
                bool clickable = buffer.TryGetPromptClickRow(row, out int wireRow, out _);
                hash.Add((byte)(clickable ? 1 : 0));
                hash.Add((byte)wireRow);
                hash.Add((byte)(wireRow >> 8));
            }

            return hash.Value;
        }

        /// <summary>FNV-1a: enough to tell two buffers apart, with no package to reference.</summary>
        private struct Fnv1a
        {
            private ulong _state;

            public Fnv1a() => _state = 14695981039346656037UL;

            public readonly ulong Value => _state;

            public void Add(byte value) => _state = (_state ^ value) * 1099511628211UL;
        }
    }
}
