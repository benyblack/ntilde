using System;
using System.Collections.Generic;
using Ntilde.Rendering;
using SkiaSharp;
using SkiaSharp.HarfBuzz;
using Xunit;

namespace Ntilde.Rendering.Tests
{
    // TextShaper builds its HarfBuzz face from tables loaded on demand instead of SKShaper's copy of the whole
    // font (183 MB for a CJK fallback, rebuilt every frame). Its output must not change, so it is compared with
    // SKShaper glyph for glyph and pixel for pixel.
    public sealed class TextShaperTests
    {
        private static readonly bool SkiaAvailable = CheckSkiaAvailable();

        private static bool CheckSkiaAvailable()
        {
            try
            {
                using var surface = SKSurface.Create(new SKImageInfo(1, 1, SKColorType.Rgba8888));
                return surface != null;
            }
            catch
            {
                return false;
            }
        }

        public static IEnumerable<object[]> Samples()
        {
            yield return new object[] { "office ffi -> != ===", 'o' };
            yield return new object[] { "中文字体渲染测试", '中' };
            yield return new object[] { "日本語のテキスト", 'の' };
            yield return new object[] { "مرحبا بالعالم", 'م' };
            yield return new object[] { "नमस्ते दुनिया", 'न' };
        }

        [Theory]
        [MemberData(nameof(Samples))]
        public void ShapesExactlyLikeSKShaper(string text, char probe)
        {
            Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
            using var typeface = CoveringTypeface(text, probe);
            using var font = new SKFont(typeface, 17f) { ScaleX = 1.1f };
            using var expectedShaper = new SKShaper(typeface);
            using var shaper = new TextShaper(typeface);

            var expected = expectedShaper.Shape(text, 3f, 5f, font);
            var actual = shaper.Shape(text, 3f, 5f, font);

            Assert.Equal(expected.Codepoints, actual.Codepoints);
            Assert.Equal(expected.Clusters, actual.Clusters);
            Assert.Equal(expected.Points, actual.Points);
            Assert.Equal(expected.Width, actual.Width);
        }

        [Theory]
        [MemberData(nameof(Samples))]
        public void DrawsTheSamePixelsAsDrawShapedText(string text, char probe)
        {
            Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
            using var typeface = CoveringTypeface(text, probe);
            using var expectedShaper = new SKShaper(typeface);
            using var shaper = new TextShaper(typeface);

            byte[] expected = Render(canvas =>
            {
                using var font = new SKFont(typeface, 20f) { Edging = SKFontEdging.Antialias };
                using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                canvas.DrawShapedText(expectedShaper, text, 4f, 30f, font, paint);
            });
            byte[] actual = Render(canvas =>
            {
                using var font = new SKFont(typeface, 20f) { Edging = SKFontEdging.Antialias };
                using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                shaper.DrawShapedText(canvas, text, 4f, 30f, font, paint);
            });

            Assert.Equal(expected, actual);
            Assert.Contains(actual, b => b != 0xFF); // something was drawn
        }

        [Fact]
        public void ATableIsReadStraightIntoTheBlobWithoutAManagedCopy()
        {
            Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
            using var typeface = CoveringTypeface("中文字体", '中');
            using var font = new SKFont(typeface, 17f);
            using (var warm = new TextShaper(typeface)) warm.Shape("中文", font);

            // Tables used to come back as a managed byte[] and then get copied again; a CJK face's cmap alone is
            // hundreds of KB. Now only the shaping results are managed allocations.
            long before = GC.GetAllocatedBytesForCurrentThread();
            using (var shaper = new TextShaper(typeface)) shaper.Shape("中文字体", font);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(allocated < 64 * 1024, $"creating a shaper and shaping allocated {allocated} managed bytes");
        }

        /// <summary>
        /// A face the host matches for <paramref name="probe"/> that has every character of <paramref name="text"/>;
        /// the test is skipped when there is none, rather than quietly shaping the sample in the default face.
        /// </summary>
        private static SKTypeface CoveringTypeface(string text, char probe)
        {
            var typeface = SKFontManager.Default.MatchCharacter(probe);
            Assert.SkipWhen(typeface is null, $"no font on this host covers '{probe}'");
            using var font = new SKFont(typeface);
            bool covers = font.ContainsGlyphs(text.Replace(" ", string.Empty, StringComparison.Ordinal));
            if (!covers)
            {
                string family = typeface!.FamilyName; // read before Dispose: the getter goes through the native handle
                typeface.Dispose();
                Assert.Skip($"the font matched for '{probe}' ({family}) lacks glyphs of \"{text}\"");
            }

            return typeface!;
        }

        private static byte[] Render(Action<SKCanvas> draw)
        {
            using var surface = SKSurface.Create(new SKImageInfo(420, 48, SKColorType.Rgba8888, SKAlphaType.Premul));
            surface.Canvas.Clear(SKColors.White);
            draw(surface.Canvas);
            using var image = surface.Snapshot();
            using var pixmap = image.PeekPixels();
            return pixmap.GetPixelSpan().ToArray();
        }
    }
}
