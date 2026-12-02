using Ntilde.Rendering;
using SkiaSharp;

namespace Ntilde.Rendering.Tests;

// The atlas is paged so that adding a glyph copies and re-uploads only the open page, never the
// whole atlas, and so that pictures recorded against a full page keep sharing one image. One atlas
// surface made a 4 MiB copy per new-glyph flush and turned one dense `cat` into GBs
// (docs/perf/2026-12-leaders-comparison.md, Gap 1).
public class GlyphAtlasPagingTests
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

    [Fact]
    public void AFullPageKeepsItsImageWhileLaterGlyphsGoToTheOpenPage()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;

        GlyphSprite sprite = AddUntilPage(cache, typeface, page: 1, out int next);
        SKImage firstPage = cache.GetAtlasImage(AtlasType.Alpha8, 0);
        SKImage openPage = cache.GetAtlasImage(AtlasType.Alpha8, sprite.Page);

        GlyphSprite later = AddDistinct(cache, typeface, next);

        Assert.Equal(1, later.Page);
        Assert.Same(firstPage, cache.GetAtlasImage(AtlasType.Alpha8, 0));
        Assert.NotSame(openPage, cache.GetAtlasImage(AtlasType.Alpha8, 1));
    }

    [Fact]
    public void ACacheHitDoesNotReplaceThePageImage()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        using var font = new SKFont(typeface, 14f);

        GlyphSprite sprite = cache.GetOrAdd("A", font, 1.0f)!.Value;
        SKImage image = cache.GetAtlasImage(sprite.Type, sprite.Page);

        Assert.Equal(sprite, cache.GetOrAdd("A", font, 1.0f)!.Value);
        Assert.Same(image, cache.GetAtlasImage(sprite.Type, sprite.Page));
    }

    [Fact]
    public void AGlyphTooBigForAPageGetsAPageOfItsOwn()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        using var small = new SKFont(typeface, 14f);
        using var huge = new SKFont(typeface, GlyphAtlas.PageSize * 1.5f);

        GlyphSprite before = cache.GetOrAdd("A", small, 1.0f)!.Value;
        GlyphSprite big = cache.GetOrAdd("W", huge, 1.0f)!.Value;
        GlyphSprite after = cache.GetOrAdd("B", small, 1.0f)!.Value;

        Assert.True(big.Rect.Width >= GlyphAtlas.PageSize || big.Rect.Height >= GlyphAtlas.PageSize,
            $"expected an oversized glyph, got {big.Rect.Width}x{big.Rect.Height}");
        Assert.NotEqual(before.Page, big.Page);
        Assert.NotEqual(big.Page, after.Page);
        Assert.True(cache.GetAtlasImage(AtlasType.Alpha8, big.Page).Width >= big.Rect.Width);
    }

    [Fact]
    public void PagesStopAtTheSamePixelBudgetAsTheOldSingleSurface()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var atlas = new GlyphAtlas();
        int pagesInBudget = GlyphAtlas.AtlasSize / GlyphAtlas.PageSize * (GlyphAtlas.AtlasSize / GlyphAtlas.PageSize);

        // With its 1px gutter, a (PageSize - 1)² glyph fills a page by itself.
        for (int i = 0; i < pagesInBudget; i++)
        {
            AtlasSlot? slot = atlas.Pack(GlyphAtlas.PageSize - 1, GlyphAtlas.PageSize - 1, AtlasType.Alpha8);
            Assert.NotNull(slot);
            Assert.Equal(i, slot.Value.Page);
        }

        Assert.Null(atlas.Pack(1, 1, AtlasType.Alpha8));
        Assert.NotNull(atlas.Pack(1, 1, AtlasType.Color)); // each type has its own budget

        atlas.Reset();
        Assert.Equal(0, atlas.PageCount(AtlasType.Alpha8));
        Assert.NotNull(atlas.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize - 1, AtlasType.Alpha8));
        Assert.Null(atlas.Pack(1, 1, AtlasType.Alpha8));
    }

    [Fact]
    public void SpritesFromBeforeARebuildStayDrawableUntilTheNextDrain()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        using var font = new SKFont(typeface, 24f);

        GlyphSprite sprite = cache.GetOrAdd("M", font, 1.0f)!.Value;
        long epoch = cache.Epoch;
        SKImage image = cache.GetAtlasImage(sprite.Type, sprite.Page);

        cache.Clear();

        Assert.NotEqual(epoch, cache.Epoch);
        SKImage? retired = cache.ResolveSpriteImage(sprite, epoch, out SKPointI origin);
        Assert.Same(image, retired);
        Assert.Equal(default, origin);
        Assert.True(HasInk(retired!, sprite.Rect), "the retired page image lost the glyph's pixels");
        Assert.Null(cache.ResolveSpriteImage(sprite, cache.Epoch, out _)); // that page is gone from the new layout

        cache.DrainDisposals();

        Assert.Null(cache.ResolveSpriteImage(sprite, epoch, out _));
    }

    [Fact]
    public void GlyphsAddedDuringAFrameDrawFromASmallDeltaUntilTheNextFrame()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        using var font = new SKFont(typeface, 24f);

        cache.BeginFrame();
        GlyphSprite first = cache.GetOrAdd("M", font, 1.0f)!.Value;
        cache.BeginFrame();
        SKImage published = cache.ResolveSpriteImage(first, cache.Epoch, out SKPointI firstOrigin)!;
        GlyphSprite later = cache.GetOrAdd("W", font, 1.0f)!.Value;

        Assert.Equal(first.Page, later.Page);
        Assert.Equal(GlyphAtlas.PageSize, published.Width);
        Assert.Equal(default, firstOrigin);

        // The published image predates the new glyph, so it is drawn from a copy of just its region.
        SKImage delta = cache.ResolveSpriteImage(later, cache.Epoch, out SKPointI origin)!;
        Assert.NotSame(published, delta);
        Assert.True(delta.Width < GlyphAtlas.PageSize && delta.Height < GlyphAtlas.PageSize,
            $"delta is {delta.Width}x{delta.Height}, not a small region");
        var inDelta = SKRect.Create(later.Rect.Left - origin.X, later.Rect.Top - origin.Y, later.Rect.Width, later.Rect.Height);
        Assert.True(HasInk(delta, inDelta), "the delta lost the glyph's pixels");
        // Same pixels as the page, including the one-pixel margin sampling can reach past the rect.
        SKImage page = cache.GetAtlasImage(later.Type, later.Page);
        Assert.Equal(Pixels(page, SKRectI.Inflate(SKRectI.Ceiling(later.Rect), 1, 1)),
            Pixels(delta, SKRectI.Inflate(SKRectI.Ceiling(inDelta), 1, 1)));

        // The next frame publishes the page once; both glyphs come from it.
        cache.BeginFrame();
        SKImage next = cache.ResolveSpriteImage(later, cache.Epoch, out SKPointI nextOrigin)!;
        Assert.Equal(default, nextOrigin);
        Assert.Same(next, cache.ResolveSpriteImage(first, cache.Epoch, out _));
        Assert.True(HasInk(next, later.Rect));
    }

    [Fact]
    public void WithinAFrameOlderGlyphsKeepThePublishedImageAndANewGlyphReusesItsDelta()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        using var font = new SKFont(typeface, 24f);

        GlyphSprite first = cache.GetOrAdd("M", font, 1.0f)!.Value;
        cache.BeginFrame();
        SKImage published = cache.ResolveSpriteImage(first, cache.Epoch, out _)!;
        GlyphSprite later = cache.GetOrAdd("W", font, 1.0f)!.Value;
        SKImage delta = cache.ResolveSpriteImage(later, cache.Epoch, out _)!;

        Assert.Same(published, cache.ResolveSpriteImage(first, cache.Epoch, out _));
        Assert.Same(delta, cache.ResolveSpriteImage(later, cache.Epoch, out _));
    }

    [Fact]
    public void AFrameThatAddsManyGlyphsPublishesEachPageOnlyOnce()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        cache.BeginFrame();
        var images = new HashSet<SKImage>(ReferenceEqualityComparer.Instance);

        // One "flush" after every new glyph, the worst case the old atlas turned into a page copy each.
        for (int i = 0; i < 40; i++)
        {
            GlyphSprite sprite = AddDistinct(cache, typeface, i);
            images.Add(cache.ResolveSpriteImage(sprite, cache.Epoch, out _)!);
        }

        long fullPages = images.Count(image => image.Width == GlyphAtlas.PageSize && image.Height == GlyphAtlas.PageSize);
        Assert.True(fullPages <= 1, $"{fullPages} whole-page images in one frame");
    }

    private static GlyphSprite AddUntilPage(GlyphCache cache, SKTypeface typeface, int page, out int next)
    {
        for (int i = 0; i < 10_000; i++)
        {
            GlyphSprite sprite = AddDistinct(cache, typeface, i);
            if (sprite.Page == page)
            {
                next = i + 1;
                return sprite;
            }
        }

        throw new InvalidOperationException($"never reached page {page}");
    }

    /// <summary>A glyph no earlier call added: size is part of the cache key.</summary>
    private static GlyphSprite AddDistinct(GlyphCache cache, SKTypeface typeface, int i)
    {
        using var font = new SKFont(typeface, 30f + i / 26);
        char c = (char)('A' + i % 26);
        return cache.GetOrAdd(c.ToString(), font, 1.0f) ?? throw new InvalidOperationException($"glyph {i} not cached");
    }

    private static SKColor[] Pixels(SKImage image, SKRectI rect)
    {
        using SKBitmap bitmap = SKBitmap.FromImage(image);
        var pixels = new List<SKColor>();
        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            for (int x = rect.Left; x < rect.Right; x++)
            {
                bool inside = x >= 0 && y >= 0 && x < bitmap.Width && y < bitmap.Height;
                pixels.Add(inside ? bitmap.GetPixel(x, y) : SKColors.Empty);
            }
        }

        return pixels.ToArray();
    }

    private static bool HasInk(SKImage image, SKRect rect)
    {
        using SKBitmap bitmap = SKBitmap.FromImage(image);
        for (int y = (int)rect.Top; y < (int)rect.Bottom; y++)
        {
            for (int x = (int)rect.Left; x < (int)rect.Right; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha > 0) return true;
            }
        }

        return false;
    }
}
