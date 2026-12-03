using System.Globalization;
using System.Text;
using Ntilde.Rendering;

namespace Ntilde.Rendering.Tests;

// The paged atlas must hold at least as many glyphs as the old single 1024² surface did, or a working set between
// the two re-rasterizes every pass. Earlier fixes handled one page-size boundary or one size at a time; these check
// every uniform size and a seeded random set of mixed sizes against a model of the old surface. Pure packing
// arithmetic, no Skia surfaces.
public class AtlasPackerCapacityTests
{
    private static readonly AtlasType[] Types = { AtlasType.Alpha8, AtlasType.Color };

    [Fact]
    public void EveryGlyphSizeFitsAtLeastAsManyAsTheOldSingleSurface()
    {
        var failures = new StringBuilder();
        int failed = 0;
        foreach (var type in Types)
        {
            for (int width = 8; width < GlyphAtlas.AtlasSize; width++)
            {
                for (int height = 8; height < GlyphAtlas.AtlasSize; height++)
                {
                    // The old surface: shelf-packed rows of padded glyphs (one-pixel gutter) across 1024².
                    int old = (GlyphAtlas.AtlasSize / (width + 1)) * (GlyphAtlas.AtlasSize / (height + 1));

                    var packer = new AtlasPacker();
                    int fitted = 0;
                    while (fitted <= old && packer.Pack(width, height, type) is not null) fitted++;

                    if (fitted < old && failed++ < 10)
                    {
                        failures.AppendLine(CultureInfo.InvariantCulture, $"{type} {width}x{height}: {fitted} fit, the old surface held {old}");
                    }

                    Assert.True(packer.PageArea(type) <= AtlasPacker.PageAreaCap);
                }
            }
        }

        Assert.True(failed == 0, $"{failed} sizes hold fewer than before:\n{failures}");
    }

    [Fact]
    public void MixedSizesFitAtLeastAsManyAsTheOldSingleSurface()
    {
        // Each mix with whether its sizes arrive in strict rotation (shelf occupancy depends on arrival order) or
        // in a seeded random order.
        var mixes = new List<((int W, int H)[] Sizes, bool Cyclic)>
        {
            // Two widths alternating on one shelf height: a 256-wide page fits two of each per shelf and two
            // shelves, where the old surface fitted seven pairs a shelf across eleven shelves.
            (new[] { (114, 85), (29, 85) }, true),
            (new[] { (127, 85), (1, 85) }, true),
            (new[] { (100, 63), (27, 63) }, true),
        };

        var random = new Random(1158);
        for (int i = 0; i < 2000; i++)
        {
            var sizes = new (int W, int H)[random.Next(1, 5)];
            for (int s = 0; s < sizes.Length; s++) sizes[s] = (Dimension(random), Dimension(random));
            mixes.Add((sizes, sizes.Length == 1));
        }

        // Every two-width alternation, both ways round, on the heights that waste most of a page (three or two
        // shelves).
        foreach (int height in new[] { 63, 85 })
        {
            for (int a = 8; a < AtlasPacker.PageSize / 2; a += 3)
            {
                for (int b = 8; b < AtlasPacker.PageSize / 2; b += 3)
                {
                    if (a != b) mixes.Add((new[] { (a, height), (b, height) }, true));
                }
            }
        }

        var failures = new StringBuilder();
        int failed = 0;
        double worst = double.MaxValue;
        foreach (var type in Types)
        {
            for (int m = 0; m < mixes.Count; m++)
            {
                // The same sequence for both packers.
                var order = new Random(m);
                var (sizes, cyclic) = mixes[m];
                var sequence = new List<(int W, int H)>();
                var oldSurface = new OldSurface();
                while (true)
                {
                    var size = cyclic ? sizes[sequence.Count % sizes.Length] : sizes[order.Next(sizes.Length)];
                    if (!oldSurface.Pack(size.W, size.H)) break;
                    sequence.Add(size);
                }

                var packer = new AtlasPacker();
                int fitted = 0;
                while (fitted < sequence.Count && packer.Pack(sequence[fitted].W, sequence[fitted].H, type) is not null) fitted++;

                worst = Math.Min(worst, (double)fitted / sequence.Count);
                if (fitted < sequence.Count && failed++ < 10)
                {
                    string mix = string.Join(", ", sizes.Select(s => $"{s.W}x{s.H}"));
                    failures.AppendLine(CultureInfo.InvariantCulture, $"{type} [{mix}]: {fitted} fit, the old surface held {sequence.Count}");
                }

                Assert.True(packer.PageArea(type) <= AtlasPacker.PageAreaCap);
            }
        }

        Assert.True(failed == 0, $"{failed} of {mixes.Count * Types.Length} mixes hold fewer than before (worst {worst:F3} of the old count):\n{failures}");
    }

    /// <summary>Small cells most often, then mid sizes, then up to a whole page.</summary>
    private static int Dimension(Random random)
    {
        double roll = random.NextDouble();
        if (roll < 0.5) return random.Next(6, 40);
        if (roll < 0.8) return random.Next(40, 130);
        return random.Next(130, AtlasPacker.PageSize - 1);
    }

    /// <summary>The atlas before pages: one 1024² surface, shelf-packed, with a one-pixel right and bottom gutter.</summary>
    private sealed class OldSurface
    {
        private int _nextX;
        private int _shelfY;
        private int _maxShelfHeight;

        public bool Pack(int width, int height)
        {
            int pw = width + 1, ph = height + 1;
            int x = _nextX, y = _shelfY, shelfHeight = _maxShelfHeight;
            if (x + pw > GlyphAtlas.AtlasSize)
            {
                y += shelfHeight;
                x = 0;
                shelfHeight = 0;
            }

            if (y + ph > GlyphAtlas.AtlasSize) return false;
            _nextX = x + pw;
            _shelfY = y;
            _maxShelfHeight = Math.Max(ph, shelfHeight);
            return true;
        }
    }

    [Fact]
    public void TheBudgetStillRefusesOnceTheGlyphAreaIsSpent()
    {
        var packer = new AtlasPacker();
        // A 1023² glyph (1024² padded) is most of the budget: a second does not fit, nor does the rest of it in
        // one glyph, but a small one does.
        Assert.NotNull(packer.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize - 1, AtlasType.Alpha8));
        Assert.Null(packer.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize - 1, AtlasType.Alpha8));
        Assert.Null(packer.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize / 2, AtlasType.Alpha8));
        Assert.NotNull(packer.Pack(10, 10, AtlasType.Alpha8));
        Assert.NotNull(packer.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize - 1, AtlasType.Color)); // each type has its own budget

        packer.Reset();
        Assert.Equal(0, packer.PageCount(AtlasType.Alpha8));
        Assert.NotNull(packer.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize - 1, AtlasType.Alpha8));
    }

    [Fact]
    public void ColourSpritesHaveAGutterOnEverySide()
    {
        var packer = new AtlasPacker();
        var first = packer.Pack(20, 20, AtlasType.Color)!.Value;
        var second = packer.Pack(20, 20, AtlasType.Color)!.Value;
        var large = packer.Pack(200, 20, AtlasType.Color)!.Value;

        // Never on a page edge, and a transparent pixel between neighbours on each side of both.
        Assert.Equal(1, first.Rect.Left);
        Assert.Equal(1, first.Rect.Top);
        Assert.Equal(first.Rect.Right + 2, second.Rect.Left);
        Assert.Equal((1, 1), ((int)large.Rect.Left, (int)large.Rect.Top));
        Assert.Equal(AtlasPacker.StripWidth, large.PageWidth);
        Assert.True(large.PageHeight >= 22);

        // Alpha sprites are drawn unfiltered at their exact size, so they keep the one gutter they share.
        var alpha = packer.Pack(20, 20, AtlasType.Alpha8)!.Value;
        Assert.Equal((0, 0), ((int)alpha.Rect.Left, (int)alpha.Rect.Top));
    }

    [Fact]
    public void UndoingANewPageRestoresThePackerAsItWas()
    {
        var packer = new AtlasPacker();
        var first = packer.Pack(10, 10, AtlasType.Alpha8)!.Value;
        Assert.True(first.NewPage);
        long area = packer.PageArea(AtlasType.Alpha8);

        // A strip for a large glyph, undone: the ordinary page stays the open one, and the strip is gone.
        Assert.True(packer.Pack(200, 200, AtlasType.Alpha8)!.Value.NewPage);
        packer.UndoNewPage(AtlasType.Alpha8);
        Assert.Equal(1, packer.PageCount(AtlasType.Alpha8));
        Assert.Equal(area, packer.PageArea(AtlasType.Alpha8));
        var next = packer.Pack(10, 10, AtlasType.Alpha8)!.Value;
        Assert.Equal((0, false), (next.Page, next.NewPage));
        var strip = packer.Pack(200, 200, AtlasType.Alpha8)!.Value;
        Assert.Equal((1, true), (strip.Page, strip.NewPage));
        var shared = packer.Pack(200, 200, AtlasType.Alpha8)!.Value;
        Assert.Equal((1, false), (shared.Page, shared.NewPage)); // large glyphs share a strip

        // A full ordinary page's successor, undone: the same glyph gets the same new page again.
        AtlasPacker.Placement opened;
        do opened = packer.Pack(100, 100, AtlasType.Alpha8)!.Value; while (!opened.NewPage);
        long before = packer.PageArea(AtlasType.Alpha8) - (long)AtlasPacker.PageSize * AtlasPacker.PageSize;
        packer.UndoNewPage(AtlasType.Alpha8);
        Assert.Equal(before, packer.PageArea(AtlasType.Alpha8));
        Assert.Equal(opened, packer.Pack(100, 100, AtlasType.Alpha8));

        // Only right after a placement that added a page.
        Assert.Throws<InvalidOperationException>(() => packer.UndoNewPage(AtlasType.Color));
        packer.Pack(1, 1, AtlasType.Alpha8);
        Assert.Throws<InvalidOperationException>(() => packer.UndoNewPage(AtlasType.Alpha8));
    }
}
