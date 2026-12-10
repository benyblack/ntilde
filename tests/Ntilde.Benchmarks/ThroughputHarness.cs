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
    /// Each payload also prints a checksum of the final buffer: every cell of history and screen, extended text,
    /// hyperlinks, underlines, each row's wrap bit and line size, the written and wrapped extents of the rows on
    /// screen (history keeps none), and the cursor. Two builds that print the same checksum left the buffer in the
    /// same state, which is how a write-path optimisation is checked against the path it replaces.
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
            var hash = new Fnv1a();
            buffer.Lock.EnterReadLock();
            try
            {
                int total = buffer.TotalLines;
                for (int row = 0; row < total; row++)
                {
                    for (int col = 0; col < buffer.Cols; col++)
                    {
                        TerminalCell cell = buffer.GetCellAbsolute(col, row);
                        hash.Add(cell.Character);
                        // The Dirty bit is render bookkeeping, not content.
                        hash.Add((uint)(cell.Flags & ~(ushort)TerminalCellFlags.Dirty));
                        hash.Add(cell.Fg);
                        hash.Add(cell.Bg);
                        if (cell.HasExtendedText) hash.Add(buffer.GetGraphemeAbsolute(col, row));
                        if (buffer.GetHyperlinkAbsolute(col, row) is { } link) hash.Add("L" + link);
                        if (buffer.GetUnderlineAbsolute(col, row) is { } underline) hash.Add("U" + underline);
                    }

                    hash.Add(buffer.IsRowWrappedAbsolute(row) ? 1u : 0u);
                    hash.Add((uint)buffer.GetLineSizeAbsolute(row));
                    // Reflow reads these two, and nothing in the cells shows them. Only a row on screen has them.
                    if (buffer.GetRowAbsolute(row) is { } onScreen)
                    {
                        hash.Add((uint)onScreen.WrittenColumns);
                        hash.Add((uint)(onScreen.WrappedColumns ?? -1));
                    }
                }
            }
            finally
            {
                buffer.Lock.ExitReadLock();
            }

            hash.Add((uint)buffer.CursorCol);
            hash.Add((uint)buffer.CursorRow);
            hash.Add(buffer.IsPendingWrap ? 1u : 0u);
            return hash.Value;
        }

        /// <summary>FNV-1a over 32-bit words: enough to tell two buffers apart, with no package to reference.</summary>
        private struct Fnv1a
        {
            private ulong _state;

            public Fnv1a() => _state = 14695981039346656037UL;

            public readonly ulong Value => _state;

            public void Add(uint word) => _state = (_state ^ word) * 1099511628211UL;

            public void Add(string text)
            {
                foreach (char c in text) Add(c);
                Add((uint)text.Length);
            }
        }
    }
}
