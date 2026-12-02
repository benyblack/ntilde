using System;
using System.Collections.Generic;
using Ntilde.Shell;
using SkiaSharp;
using SkiaSharp.HarfBuzz;
using Xunit;

namespace Ntilde.Tests.Rendering
{
    // TextShaper builds its HarfBuzz face from tables loaded on demand instead of SKShaper's copy of the whole
    // font (183 MB for a CJK fallback, rebuilt every frame). Its output must not change, so it is compared with
    // SKShaper glyph for glyph and pixel for pixel.
    public sealed class TextShaperTests
    {
        public static IEnumerable<object[]> Samples()
        {
            yield return new object[] { "office ffi -> != ===", 'o' };
            yield return new object[] { "中文字体渲染测试", '中' };
            yield return new object[] { "日本語のテキスト", '日' };
            yield return new object[] { "مرحبا بالعالم", 'م' };
            yield return new object[] { "नमस्ते दुनिया", 'न' };
        }

        [Theory]
        [MemberData(nameof(Samples))]
        public void ShapesExactlyLikeSKShaper(string text, char probe)
        {
            using var typeface = TypefaceFor(probe);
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
            using var typeface = TypefaceFor(probe);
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
        public void TheCacheKeepsOneShaperPerTypefaceUntilClearedAndDrained()
        {
            using var cache = new TextShaperCache();
            using var typeface = SKTypeface.Default;

            TextShaper first = cache.GetOrCreate(typeface);
            Assert.Same(first, cache.GetOrCreate(typeface));

            cache.Clear();
            // A frame already drawing with the shaper can still use it until the next drain.
            Assert.NotEmpty(first.Shape("abc", new SKFont(typeface, 12f)).Codepoints);
            TextShaper second = cache.GetOrCreate(typeface);
            Assert.NotSame(first, second);

            cache.DrainDisposals();
            Assert.Same(second, cache.GetOrCreate(typeface));
            Assert.Equal(1, cache.Count);
        }

        private static SKTypeface TypefaceFor(char probe) =>
            SKFontManager.Default.MatchCharacter(probe) ?? SKTypeface.Default;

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
