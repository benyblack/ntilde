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
    public void PagesStopAtTheGlyphBudget()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var atlas = new GlyphAtlas();
        int pagesInBudget = (int)(AtlasPacker.GlyphAreaBudget / (GlyphAtlas.PageSize * GlyphAtlas.PageSize));

        // With its 1px gutter, a (PageSize - 1)² glyph is a page's area; four share a strip.
        int perStrip = AtlasPacker.StripWidth / GlyphAtlas.PageSize;
        for (int i = 0; i < pagesInBudget; i++)
        {
            AtlasSlot? slot = atlas.Pack(GlyphAtlas.PageSize - 1, GlyphAtlas.PageSize - 1, AtlasType.Alpha8);
            Assert.NotNull(slot);
            Assert.Equal(i / perStrip, slot.Value.Page);
        }

        Assert.Null(atlas.Pack(1, 1, AtlasType.Alpha8));
        Assert.NotNull(atlas.Pack(1, 1, AtlasType.Color)); // each type has its own budget

        atlas.Reset();
        Assert.Equal(0, atlas.PageCount(AtlasType.Alpha8));
        Assert.NotNull(atlas.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize - 1, AtlasType.Alpha8));
        Assert.Null(atlas.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize - 1, AtlasType.Alpha8));
    }

    [Fact]
    public void APageWhoseSurfaceCannotBeMadeIsNotReserved()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        bool fail = false;
        using var atlas = new GlyphAtlas(info => fail ? null : SKSurface.Create(info));
        AtlasSlot first = atlas.Pack(10, 10, AtlasType.Alpha8)!.Value;

        fail = true;
        Assert.Throws<InvalidOperationException>(() => atlas.Pack(200, 200, AtlasType.Alpha8));
        Assert.Equal(1, atlas.PageCount(AtlasType.Alpha8));
        Assert.Equal(GlyphAtlas.PageSize * GlyphAtlas.PageSize * 4L, atlas.AllocatedBytes);

        // Once memory is back, the next page gets the index of the one that failed, and has a surface to draw on.
        fail = false;
        AtlasSlot large = atlas.Pack(200, 200, AtlasType.Alpha8)!.Value;
        Assert.Equal(1, large.Page);
        atlas.DrawGlyph(large, canvas => canvas.Clear(SKColors.White), AtlasType.Alpha8);
        Assert.Equal(first.Page, atlas.Pack(10, 10, AtlasType.Alpha8)!.Value.Page);
    }

    [Fact]
    public void AColourSpriteSamplesTransparentPixelsOnEverySideWhereverItIsPacked()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        // Colour sprites are drawn with linear filtering, so the ring of pixels round each one is what an edge
        // sample blends with. It must be transparent at a page's top-left corner as much as in the interior.
        using var atlas = new GlyphAtlas();
        var slots = new List<AtlasSlot>();
        for (int i = 0; i < 12; i++) slots.Add(atlas.Pack(30, 30, AtlasType.Color)!.Value);
        slots.Add(atlas.Pack(200, 30, AtlasType.Color)!.Value);
        foreach (var slot in slots) atlas.DrawGlyph(slot, canvas => canvas.Clear(SKColors.Red), AtlasType.Color);

        foreach (var slot in slots)
        {
            using var page = atlas.GeneratePageImage(AtlasType.Color, slot.Page);
            using var bitmap = SKBitmap.FromImage(page);
            var r = SKRectI.Round(slot.Rect);
            Assert.True(r.Left >= 1 && r.Top >= 1 && r.Right < bitmap.Width && r.Bottom < bitmap.Height, $"{r} touches its {bitmap.Width}x{bitmap.Height} page's edge");
            for (int x = r.Left - 1; x <= r.Right; x++)
            {
                Assert.Equal(0, bitmap.GetPixel(x, r.Top - 1).Alpha);
                Assert.Equal(0, bitmap.GetPixel(x, r.Bottom).Alpha);
            }

            for (int y = r.Top - 1; y <= r.Bottom; y++)
            {
                Assert.Equal(0, bitmap.GetPixel(r.Left - 1, y).Alpha);
                Assert.Equal(0, bitmap.GetPixel(r.Right, y).Alpha);
            }
        }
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

        // The next frame start publishes the page again (nothing else has); both glyphs come from it.
        cache.BeginFrame();
        SKImage next = cache.ResolveSpriteImage(later, cache.Epoch, out SKPointI nextOrigin)!;
        Assert.NotSame(published, next);
        Assert.Equal(default, nextOrigin);
        Assert.Same(next, cache.ResolveSpriteImage(first, cache.Epoch, out _));

        // The delta drew the same pixels the page holds, including the one-pixel margin sampling can reach.
        Assert.Equal(Pixels(next, SKRectI.Inflate(SKRectI.Ceiling(later.Rect), 1, 1)),
            Pixels(delta, SKRectI.Inflate(SKRectI.Ceiling(inDelta), 1, 1)));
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
    public void AFrameThatAddsManyGlyphsToOnePageNeverRepublishesIt()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;

        // A page already published at a frame start, then a frame that rasterizes 150 small glyphs onto it with
        // a "flush" after every one: the worst case, which the old atlas turned into a page copy each. (Before
        // this fix a 32-delta cap re-published the page mid-frame every 32 glyphs.)
        GlyphSprite seed = AddSmall(cache, typeface, 0);
        cache.BeginFrame();
        SKImage published = cache.ResolveSpriteImage(seed, cache.Epoch, out _)!;
        var images = new HashSet<SKImage>(ReferenceEqualityComparer.Instance) { published };
        for (int i = 1; i <= 150; i++)
        {
            GlyphSprite sprite = AddSmall(cache, typeface, i);
            Assert.Equal(seed.Page, sprite.Page);
            SKImage image = cache.ResolveSpriteImage(sprite, cache.Epoch, out SKPointI origin)!;
            images.Add(image);
            var inImage = SKRect.Create(sprite.Rect.Left - origin.X, sprite.Rect.Top - origin.Y, sprite.Rect.Width, sprite.Rect.Height);
            Assert.True(HasInk(image, inImage), $"glyph {i} is missing from the image it resolves to");
        }

        int fullPages = images.Count(image => image.Width == GlyphAtlas.PageSize && image.Height == GlyphAtlas.PageSize);
        Assert.Equal(1, fullPages); // only the frame-start publication
        Assert.Same(published, cache.ResolveSpriteImage(seed, cache.Epoch, out _));
    }

    [Fact]
    public void DisposingTheCacheTakesNoNewPageImageAndFreesThoseHandedOut()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var typeface = SKTypeface.Default;
        var cache = new GlyphCache();

        // A published page drawn into since, as a one-shot capture leaves it: its newest glyph is in a delta.
        GlyphSprite seed = AddSmall(cache, typeface, 0);
        cache.BeginFrame();
        SKImage published = cache.ResolveSpriteImage(seed, cache.Epoch, out _)!;
        GlyphSprite fresh = AddSmall(cache, typeface, 1);
        SKImage delta = cache.ResolveSpriteImage(fresh, cache.Epoch, out _)!;
        Assert.NotSame(published, delta);
        int publications = cache.PagePublications;

        cache.Dispose();

        // Nothing can draw from the layout after this, so the dirty page is not snapshotted just to be destroyed.
        Assert.Equal(publications, cache.PagePublications);
        Assert.Equal(IntPtr.Zero, published.Handle);
        Assert.Equal(IntPtr.Zero, delta.Handle);
        Assert.Equal(0, cache.AllocatedAtlasBytes);
    }

    [Fact]
    public void APageImageStaysDrawableAfterTheDrainWhenADeltaCoveredTheWholePage()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        // A pinned face, so the glyph's size does not depend on the host's default font.
        using var typeface = PinnedTypeface();
        // A glyph over half a strip wide gets a page of exactly its padded size, so its delta (the glyph plus the
        // one-pixel margin) is the whole page, and for a whole-surface region the surface hands back its cached
        // snapshot: the same image object the next frame then publishes.
        const string text = "_";
        using var font = new SKFont(typeface, SizeForInkWidth(typeface, text, 700));
        using var cache = new GlyphCache();

        cache.BeginFrame();
        GlyphSprite sprite = cache.GetOrAdd(text, font, 1.0f)!.Value;
        Assert.True(sprite.Rect.Width > AtlasPacker.StripWidth / 2, "setup: the glyph should get a page of its own");
        Assert.NotNull(cache.ResolveSpriteImage(sprite, cache.Epoch, out _)); // the whole-page delta

        cache.BeginFrame();   // publishes the page, retiring the delta
        cache.DrainDisposals();

        SKImage published = cache.ResolveSpriteImage(sprite, cache.Epoch, out SKPointI origin)!;
        Assert.NotEqual(IntPtr.Zero, published.Handle);
        Assert.Equal(default, origin);
        Assert.True(HasInk(published, sprite.Rect), "the published page lost the glyph after the drain");
    }

    [Fact]
    public void TheEpochComesWithTheSprite()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        using var font = new SKFont(typeface, 14f);

        Assert.NotNull(cache.GetOrAdd("A", font, 1.0f, SKColors.White, out long before));
        Assert.Equal(cache.Epoch, before);

        cache.Clear(); // a font change on the UI thread
        Assert.NotNull(cache.GetOrAdd("A", font, 1.0f, SKColors.White, out long after));
        Assert.NotEqual(before, after);
        Assert.Equal(cache.Epoch, after);
    }

    [Fact]
    public void APublishedPageIsLookedUpOncePerBatch()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        using var font = new SKFont(typeface, 14f);

        GlyphSprite sprite = cache.GetOrAdd("A", font, 1.0f)!.Value;
        Assert.False(cache.TryGetPublishedPage(sprite.Type, sprite.Page, cache.Epoch, out _, out _)); // no frame yet

        cache.BeginFrame();
        Assert.True(cache.TryGetPublishedPage(sprite.Type, sprite.Page, cache.Epoch, out SKImage image, out long version));
        Assert.True(sprite.Version <= version);
        Assert.Same(image, cache.ResolveSpriteImage(sprite, cache.Epoch, out _));
    }

    [Fact]
    public void AllocatedAtlasBytesCountsThePagesInUse()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var cache = new GlyphCache();
        using var typeface = SKTypeface.Default;
        using var font = new SKFont(typeface, 14f);

        Assert.Equal(0, cache.AllocatedAtlasBytes);
        cache.GetOrAdd("A", font, 1.0f);
        Assert.Equal(GlyphAtlas.PageSize * GlyphAtlas.PageSize * 4L, cache.AllocatedAtlasBytes);
    }

    [Fact]
    public void LongGlyphsGetAPageSizedToThemOrShareAStrip()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var atlas = new GlyphAtlas();

        // Over half a strip wide, nothing could share its strip: a 513x21 page, the glyph with its gutter, not a
        // 1024² page and the type's entire budget.
        Assert.NotNull(atlas.Pack(512, 20, AtlasType.Alpha8));
        Assert.Equal(513L * 21 * 4, atlas.AllocatedBytes);

        // Narrower long glyphs share a strip: one shelf of the old surface.
        AtlasSlot first = atlas.Pack(400, 20, AtlasType.Alpha8)!.Value;
        Assert.Equal(first.Page, atlas.Pack(400, 18, AtlasType.Alpha8)!.Value.Page);
        Assert.Equal(2, atlas.PageCount(AtlasType.Alpha8));

        // The working set still fits beside them.
        for (int i = 0; i < 15; i++)
        {
            Assert.NotNull(atlas.Pack(GlyphAtlas.PageSize - 1, GlyphAtlas.PageSize - 1, AtlasType.Alpha8));
        }
    }

    [Fact]
    public void AnOversizedGlyphLeavesTheOrdinaryPageOpen()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var atlas = new GlyphAtlas();

        // Small glyphs alternating with distinct long, narrow ones: the long ones share strips (two to a strip),
        // and the small ones keep filling the same ordinary page instead of a fresh 256² page per pair.
        int? ordinary = null;
        for (int i = 0; i < 10; i++)
        {
            AtlasSlot small = atlas.Pack(10, 12, AtlasType.Alpha8)!.Value;
            ordinary ??= small.Page;
            Assert.Equal(ordinary, small.Page);
            Assert.NotNull(atlas.Pack(400, 12, AtlasType.Alpha8));
        }

        Assert.Equal(1 + 5, atlas.PageCount(AtlasType.Alpha8));
    }

    [Fact]
    public void AWarmRowOfTallNarrowGlyphsIsOneDrawCall()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        // Zoomed or high-DPI text: a bar is narrow and over half a page tall. The old surface held a shelf of them
        // in one image; a page each would make a warm row of them a DrawAtlas call per glyph.
        using var typeface = PinnedTypeface();
        using var cache = new GlyphCache();
        var sprites = new List<GlyphSprite>();
        for (int i = 0; i < 20; i++)
        {
            using var font = new SKFont(typeface, 180f + i * 0.5f); // size is part of the key: 20 distinct glyphs
            sprites.Add(cache.GetOrAdd("|", font, 1.0f)!.Value);
        }

        Assert.All(sprites, sprite => Assert.True(
            sprite.Rect.Height > GlyphAtlas.PageSize / 2 && sprite.Rect.Width < GlyphAtlas.PageSize / 4,
            $"setup: {sprite.Rect} should be tall and narrow"));

        // The next frame draws the row warm, grouped by image exactly as the draw operation groups a batch.
        cache.BeginFrame();
        var images = new SKImage?[sprites.Count];
        var dest = new SKRect[sprites.Count];
        for (int i = 0; i < sprites.Count; i++)
        {
            images[i] = cache.ResolveSpriteImage(sprites[i], cache.Epoch, out _);
            dest[i] = SKRect.Create(i * 30, 0, sprites[i].Rect.Width, sprites[i].Rect.Height);
        }

        var groups = new List<AtlasDrawGrouping.Group>();
        AtlasDrawGrouping.Assign(images, dest, new int[sprites.Count], groups);
        Assert.Single(groups);
    }

    [Theory]
    [InlineData(1 << 30, 1)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(1, (1 << 30) + 1)]
    [InlineData(GlyphAtlas.AtlasSize, 1)]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    public void SizesItCanNeverHoldAreRejectedBeforeAnyRounding(int width, int height)
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");

        using var atlas = new GlyphAtlas();
        Assert.Null(atlas.Pack(width, height, AtlasType.Alpha8)); // and returns: no doubling loop to overflow
        Assert.Equal(0, atlas.AllocatedBytes);
    }

    private static SKTypeface PinnedTypeface() =>
        SKTypeface.FromFile(Path.Combine(AppContext.BaseDirectory, "Fonts", "JetBrainsMonoNL-Regular.ttf"))
        ?? throw new InvalidOperationException("the pinned test font did not load");

    /// <summary>
    /// A font size at which <paramref name="text"/>'s ink is exactly <paramref name="width"/> pixels wide, measured
    /// as the cache measures it.
    /// </summary>
    private static float SizeForInkWidth(SKTypeface typeface, string text, int width)
    {
        for (float size = 100f; size < 4000f; size += 0.05f)
        {
            using var font = new SKFont(typeface, size) { Edging = SKFontEdging.Antialias, Hinting = SKFontHinting.Full, Subpixel = true };
            font.MeasureText(text, out SKRect bounds);
            int inkWidth = (int)Math.Ceiling(bounds.Right) - (int)Math.Floor(bounds.Left);
            if (inkWidth == width) return size;
            if (inkWidth > width) break;
        }

        throw new InvalidOperationException($"no size gives \"{text}\" ink {width} px wide");
    }

    /// <summary>A small glyph no earlier call added (size is part of the cache key), so 150 share a page.</summary>
    private static GlyphSprite AddSmall(GlyphCache cache, SKTypeface typeface, int i)
    {
        using var font = new SKFont(typeface, 12f + i * 0.001f);
        char c = (char)('a' + i % 26);
        return cache.GetOrAdd(c.ToString(), font, 1.0f) ?? throw new InvalidOperationException($"glyph {i} not cached");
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
