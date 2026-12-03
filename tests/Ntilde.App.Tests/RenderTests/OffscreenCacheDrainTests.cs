using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Ntilde.Rendering;
using Ntilde.Shell;
using Ntilde.VT;
using SkiaSharp;
using Xunit;

namespace Ntilde.Tests.RenderTests
{
    /// <summary>
    /// The view's glyph and shaper caches are disposed at frame-start drains, which belong to the render thread. An
    /// off-screen pass (the agent-host <c>live</c> capture, Export Snapshot) renders the same view on the UI thread
    /// while the compositor may be drawing a live frame with an atlas image or a HarfBuzz font the cache has just
    /// retired, so that pass must not drain them.
    /// </summary>
    public sealed class OffscreenCacheDrainTests
    {
        [AvaloniaFact]
        public void AnOffscreenCaptureLeavesRetiredAtlasImagesAndShapersToTheLiveFrame()
        {
            using var pane = new Ntilde.Controls.TerminalPane();
            pane.CreateAndWireParser();
            pane.Parser!.Process("\u001b[1;1Hhello world");
            pane.ApplySettings(new TerminalSettings { FontFamily = "Consolas", FontSize = 14, WindowOpacity = 1.0 });

            var window = new Window { Content = pane, Width = 680, Height = 280 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame();
                var view = Assert.IsType<TerminalView>(pane.ActiveControl);
                var caches = view.RenderCachesForTest;
                Assert.True(caches.Glyphs.EntryCount > 0, "setup: the live frame drew through the glyph atlas");

                // What a live frame could be using when the font changes: a page image and a shaper.
                using var typeface = SKTypeface.Default;
                using var font = new SKFont(typeface, 14f);
                caches.Glyphs.GetOrAdd("Q", font, 1.0f);
                caches.Glyphs.BeginFrame();
                GlyphSprite sprite = caches.Glyphs.GetOrAdd("Q", font, 1.0f)!.Value;
                SKImage pageImage = caches.Glyphs.ResolveSpriteImage(sprite, caches.Glyphs.Epoch, out _)!;
                TextShaper shaper = caches.Shapers.GetOrCreate(typeface);
                caches.Glyphs.Clear();
                caches.Shapers.Clear();

                int entries = caches.Glyphs.EntryCount;
                long atlasBytes = caches.Glyphs.AllocatedAtlasBytes;
                long epoch = caches.Glyphs.Epoch;
                var capture = pane.CaptureLiveForAgent(maxWidth: 0, scale: 1.0);
                Assert.NotNull(capture);
                Assert.True(HasText(capture!.Value.Png), "the capture drew no text");

                // The capture drew through an atlas of its own, not the direct-text fallback a missing atlas would
                // take (which loses per-glyph font resolution), and the live one is exactly as it was.
                Assert.True(view.LastOffscreenGlyphEntriesForTest > 0, "the capture drew no glyph through its own atlas");
                Assert.Equal(entries, caches.Glyphs.EntryCount);
                Assert.Equal(atlasBytes, caches.Glyphs.AllocatedAtlasBytes);
                Assert.Equal(epoch, caches.Glyphs.Epoch);
                Assert.NotEqual(IntPtr.Zero, pageImage.Handle);
                Assert.False(shaper.IsDisposed);

                // The next live frame is where they go.
                view.InvalidateVisual();
                window.CaptureRenderedFrame();
                Assert.Equal(IntPtr.Zero, pageImage.Handle);
                Assert.True(shaper.IsDisposed);
            }
            finally
            {
                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                window.Close();
            }
        }

        private static bool HasText(byte[] png)
        {
            using var bitmap = SKBitmap.Decode(png) ?? throw new InvalidOperationException("capture PNG did not decode");
            var background = bitmap.GetPixel(bitmap.Width - 1, bitmap.Height - 1);
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    if (bitmap.GetPixel(x, y) != background) return true;
                }
            }

            return false;
        }
    }
}
