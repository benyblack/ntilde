using System;
using Ntilde.Shell;
using Avalonia.Headless.XUnit;
using Ntilde.Platform;
using Ntilde.Rendering;
using Ntilde.Tests.Infra;
using Ntilde.VT;
using SkiaSharp;
using Xunit;

namespace Ntilde.Tests.RenderTests
{
    /// <summary>
    /// #127: the rendering pipeline's caches were not protected by CI. A regression that silently
    /// defeated the row cache — say an accidental per-frame invalidation — would have passed cleanly.
    ///
    /// The `Render Metrics` CI job already existed and looked like protection, but the tests behind it
    /// only called <c>RendererStatistics.RecordFrame(...)</c> by hand and asserted the counter moved.
    /// They never rendered anything. `RendererMetricsTests` says as much in a closing comment. A job
    /// that tests the bookkeeping class rather than the renderer is worse than no job: it reads as
    /// coverage.
    ///
    /// These tests render for real, through <c>TerminalDrawOperation</c> to an offscreen surface, and
    /// assert on counters rather than on frame *times* — deterministic on a shared CI runner, where a
    /// millisecond threshold would flake. #127 defers timing thresholds to nightly for that reason;
    /// this is the part that can gate a PR today.
    ///
    /// Tagged `RenderMetrics` so the existing job picks them up with no workflow change.
    /// </summary>
    [Trait("Category", "RenderMetrics")]
    [Collection("RendererStatistics")]
    public sealed class RenderCacheEffectivenessTests
    {
        private static readonly CellMetrics Metrics = new()
        {
            CellWidth = 8.4f,
            CellHeight = 18.0f,
            Baseline = 14.0f,
            Ascent = 14.0f,
            Descent = 4.0f
        };

        private const int Cols = 40;
        private const int Rows = 10;

        private static TerminalBuffer BufferWithContent()
        {
            var buffer = new TerminalBuffer(Cols, Rows);
            var parser = new AnsiParser(buffer);
            for (int i = 0; i < Rows - 1; i++)
            {
                parser.Process($"line {i} with some content\r\n");
            }
            return buffer;
        }

        private static void Render(TerminalBuffer buffer, RowImageCache? rowCache, GlyphCache? glyphCache)
        {
            using var bitmap = SnapshotService.Capture(
                buffer,
                Metrics,
                (int)(Cols * Metrics.CellWidth),
                (int)(Rows * Metrics.CellHeight),
                new SnapshotCaptureOptions
                {
                    HideCursor = true,
                    RowCache = rowCache,
                    GlyphCache = glyphCache
                });
        }

        [AvaloniaFact]
        public void SecondFrameOfUnchangedContent_IsServedFromTheRowCache()
        {
            var buffer = BufferWithContent();
            using var rowCache = new RowImageCache();

            // Frame 1 populates the cache: every renderable row is a miss.
            RendererStatistics.Reset();
            Render(buffer, rowCache, glyphCache: null);
            long firstHits = RendererStatistics.RowCacheHits;
            long firstMisses = RendererStatistics.RowCacheMisses;

            Assert.True(firstMisses > 0, "first frame should have populated the row cache");
            Assert.Equal(0, firstHits);

            // Frame 2 renders the same unchanged buffer. Row identity and revision are unchanged, so
            // every row that was cached must come back as a hit. This is the assertion that fails if
            // something starts invalidating rows every frame.
            RendererStatistics.Reset();
            Render(buffer, rowCache, glyphCache: null);
            long secondHits = RendererStatistics.RowCacheHits;
            long secondMisses = RendererStatistics.RowCacheMisses;

            Assert.True(
                secondHits > 0,
                $"second frame of identical content produced {secondHits} row-cache hits and "
                + $"{secondMisses} misses - the row cache is not being consulted or is being "
                + "invalidated every frame (#127).");

            Assert.True(
                secondHits >= secondMisses,
                $"second frame of identical content was mostly misses ({secondMisses} misses vs "
                + $"{secondHits} hits) - row caching has regressed (#127).");
        }

        [AvaloniaFact]
        public void SelfContainedBidiRowIsCachedAndAnEditRepaintsReorderedCells()
        {
            const string text = "title \u2067سلام \u2066TransactionsList.md\u2069 دنیا\u2069";
            // Replace one logical Persian letter whose glyph is far from the dirty span.
            const string edit = "\x1b[1;7H\u2067ن";
            using var warm = new DrawPathHarness(Cols, Rows);
            using var fresh = new DrawPathHarness(Cols, Rows, withRowCache: false);

            warm.Parser.Process(text);
            fresh.Parser.Process(text);
            warm.DrawFrame();
            fresh.DrawFrame();
            Assert.Equal(fresh.Pixels(), warm.Pixels());

            RendererStatistics.Reset();
            warm.DrawFrame();
            Assert.Equal(Rows, RendererStatistics.RowCacheHits);

            warm.Parser.Process(edit);
            fresh.Parser.Process(edit);
            warm.DrawFrame();
            fresh.DrawFrame();
            Assert.Equal(fresh.Pixels(), warm.Pixels());
        }

        [AvaloniaFact]
        public void MutatingOneRow_InvalidatesOnlyThatRow()
        {
            // The complement of the test above, and the reason it isn't enough on its own: a cache
            // that never invalidates would also pass "second frame is all hits". Touching one row must
            // cost exactly one miss, not a full redraw.
            var buffer = BufferWithContent();
            using var rowCache = new RowImageCache();

            Render(buffer, rowCache, glyphCache: null);   // populate

            // Rewrite the top row in place. Its revision changes; every other row's does not.
            var parser = new AnsiParser(buffer);
            parser.Process("\u001b[1;1H");
            parser.Process("CHANGED");

            RendererStatistics.Reset();
            Render(buffer, rowCache, glyphCache: null);

            long hits = RendererStatistics.RowCacheHits;
            long misses = RendererStatistics.RowCacheMisses;

            Assert.True(hits > 0, $"expected untouched rows to stay cached; got {hits} hits");

            // Both bounds are load-bearing, and the lower one is easy to forget: without it a cache
            // that ignored the revision entirely - always hitting, never noticing the edit - would
            // pass this test while rendering stale pixels. Verified by mutating Key.Equals to compare
            // only RowId, which makes this assertion the one that fires.
            Assert.True(
                misses >= 1,
                $"editing a row produced {misses} row-cache misses - the edited row was served from "
                + "cache, so the revision is not part of the key and the frame renders stale (#127).");

            Assert.True(
                misses <= 2,
                $"editing one row caused {misses} row-cache misses (with {hits} hits) - the "
                + "invalidation is wider than the change (#127). Two are allowed: the edited row, and "
                + "the cursor row if it differs.");
        }

        [AvaloniaTheory]
        [InlineData("\x1b[5mBLINK", 1)]
        [InlineData("\x1b[5m     ", 0)]
        [InlineData("\x1b[5;8mHIDDEN", 0)]
        [InlineData("\x1b[5;4m     ", 0)]
        [InlineData("\x1b[5;4:3m     ", 1)]
        [InlineData("\x1b[5;9m     ", 1)]
        public void BlinkPhaseChange_RedrawsOnlyAnimatedInk_AndRestoresCachingAfterRemoval(string content, int animatedRows)
        {
            using var harness = new DrawPathHarness(Cols, Rows);
            harness.Parser.Process("\x1b[?25l" + content + "\x1b[0m\r\nsteady");
            harness.DrawFrame();
            var visible = harness.Pixels();

            RendererStatistics.Reset();
            harness.DrawFrame(textBlinkVisible: false);
            if (animatedRows == 0) Assert.Equal(visible, harness.Pixels());
            else Assert.NotEqual(visible, harness.Pixels());
            Assert.Equal(Rows - animatedRows, RendererStatistics.RowCacheHits);
            Assert.Equal(animatedRows, RendererStatistics.RowCacheMisses);

            harness.Parser.Process("\x1b[1;1HBLINK");
            harness.DrawFrame(); // record the now-steady row
            RendererStatistics.Reset();
            harness.DrawFrame();
            Assert.Equal(Rows, RendererStatistics.RowCacheHits);
            Assert.Equal(0, RendererStatistics.RowCacheMisses);
        }

        [AvaloniaFact]
        public void ReverseVideoToggle_RepaintsEveryRowOnce_ThenCachesAgain()
        {
            // DECSCNM (#831) recolors every row without changing a cell: the toggle frame must miss
            // the row cache on every row (a stale picture would show the old colors), and the frame
            // after it must be all hits again (no per-frame invalidation while the mode is set).
            using var harness = new DrawPathHarness(Cols, Rows);
            harness.Parser.Process("\x1b[?25lplain \x1b[7minverse\x1b[0m \x1b[31mred\x1b[0m\r\nsteady");
            harness.DrawFrame();

            foreach (string toggle in new[] { "\x1b[?5h", "\x1b[?5l" })
            {
                harness.Parser.Process(toggle);
                RendererStatistics.Reset();
                harness.DrawFrame();
                Assert.Equal(0, RendererStatistics.RowCacheHits);
                Assert.Equal(Rows, RendererStatistics.RowCacheMisses);

                RendererStatistics.Reset();
                harness.DrawFrame();
                Assert.Equal(Rows, RendererStatistics.RowCacheHits);
                Assert.Equal(0, RendererStatistics.RowCacheMisses);
            }
        }

        [AvaloniaFact]
        public void ACaptureOwnedAtlasIsDrainedAtEachCapture()
        {
            // A caller that reuses its own atlas across captures owns it exclusively, so each capture is a frame
            // boundary for it: a layout retired between captures is disposed at the next one, not kept until the
            // atlas is.
            var buffer = BufferWithContent();
            using var glyphCache = new GlyphCache();
            Render(buffer, rowCache: null, glyphCache: glyphCache);
            Assert.True(glyphCache.EntryCount > 0, "setup: the capture drew through the atlas");
            SKImage page = glyphCache.GetAtlasImage(AtlasType.Alpha8, 0);

            glyphCache.Clear(); // retires the layout, page image included
            Render(buffer, rowCache: null, glyphCache: glyphCache);

            Assert.Equal(IntPtr.Zero, page.Handle);
            Assert.True(glyphCache.EntryCount > 0, "the second capture drew through the new layout");
        }

        [AvaloniaFact]
        public void GlyphAtlasIsReusedAcrossFrames_WithoutResetting()
        {
            var buffer = BufferWithContent();
            using var glyphCache = new GlyphCache();

            long resetsBefore = RendererStatistics.GlyphAtlasResets;

            Render(buffer, rowCache: null, glyphCache: glyphCache);
            int entriesAfterFirstFrame = glyphCache.EntryCount;
            Assert.True(entriesAfterFirstFrame > 0, "first frame should have populated the glyph atlas");

            // Same content again: the atlas should be reused, not rebuilt. Entry count must not grow,
            // because every glyph is already resident, and the atlas must not have been reset.
            for (int i = 0; i < 5; i++)
            {
                Render(buffer, rowCache: null, glyphCache: glyphCache);
            }

            Assert.Equal(entriesAfterFirstFrame, glyphCache.EntryCount);
            Assert.Equal(resetsBefore, RendererStatistics.GlyphAtlasResets);
        }

        [AvaloniaFact]
        public void ScrollingOutput_ServesTheMovedRowsFromTheRowCache()
        {
            // #657: output scrolling a line moves every row up one, unchanged. ScrollUp also touched each row's
            // revision, so every row missed the cache, every frame, for as long as output streamed - the case a cache
            // is for. Only the new bottom row (and the row the text went into) should be drawn afresh.
            var buffer = BufferWithContent();
            var parser = new AnsiParser(buffer);
            using var rowCache = new RowImageCache();
            Render(buffer, rowCache, glyphCache: null);

            parser.Process("one more line\r\n");
            RendererStatistics.Reset();
            Render(buffer, rowCache, glyphCache: null);

            Assert.True(
                RendererStatistics.RowCacheHits >= Rows - 3,
                $"after a one-line scroll: {RendererStatistics.RowCacheHits} hits, {RendererStatistics.RowCacheMisses} misses (#657)");
        }

        [AvaloniaFact]
        public void AScrolledFrame_DrawnFromWarmCaches_MatchesAFreshTerminalsFirstFrame()
        {
            // The other half of #657. A moved row keeps its revision now, so what keys by viewport index must also key
            // by row Id - the snapshot's row-cell cache, the dirty tracking - and a row picture reused after its row
            // moved must land where the row now is. A terminal drawing from caches warmed frame after frame must show
            // what a new terminal, fed the same output and drawn once, shows: nothing in that one can be stale.
            // Drawn as a live view draws (DrawPathHarness); an off-screen capture takes a path without those caches.
            var output = new System.Text.StringBuilder();
            using var warm = new DrawPathHarness(120, 12);
            void Feed(string text)
            {
                output.Append(text);
                warm.Parser.Process(text);
            }

            for (int i = 0; i < 11; i++)
            {
                Feed(DrawPathHarness.TypicalLine(i) + "\r\n");
            }

            warm.DrawFrame();
            for (int step = 0; step < 4; step++)
            {
                Feed($"\x1b[3{step + 1}mscrolled line {step}\x1b[0m and some text after it\r\n");
                warm.DrawFrame();

                using var fresh = new DrawPathHarness(120, 12);
                fresh.Parser.Process(output.ToString());
                fresh.DrawFrame();
                Assert.True(warm.Pixels().AsSpan().SequenceEqual(fresh.Pixels()), $"scroll {step}: the warm frame differs from a fresh terminal's (#657)");
            }
        }

        [AvaloniaFact]
        public void RenderingWithoutARowCache_ReportsNoHits()
        {
            // Guards the guard: if `RowCache = null` still produced hits, the tests above would be
            // measuring something other than the cache they think they are.
            var buffer = BufferWithContent();

            RendererStatistics.Reset();
            Render(buffer, rowCache: null, glyphCache: null);
            Render(buffer, rowCache: null, glyphCache: null);

            Assert.Equal(0, RendererStatistics.RowCacheHits);
            Assert.True(RendererStatistics.RowCacheMisses > 0);
        }
    }
}
