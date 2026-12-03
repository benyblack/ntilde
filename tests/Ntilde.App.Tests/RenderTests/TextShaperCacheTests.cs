using Ntilde.Rendering;
using Ntilde.Shell;
using SkiaSharp;
using Xunit;

namespace Ntilde.Tests.Rendering
{
    // The view's shapers outlive draw operations (which are built per frame) and are disposed only at a frame-start
    // drain, so a frame already shaping with one keeps it.
    public sealed class TextShaperCacheTests
    {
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
            Assert.True(first.IsDisposed);
            Assert.False(second.IsDisposed);
            Assert.Same(second, cache.GetOrCreate(typeface));
            Assert.Equal(1, cache.Count);
        }
    }
}
