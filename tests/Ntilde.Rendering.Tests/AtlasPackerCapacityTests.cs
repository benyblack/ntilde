using System.Text;
using Ntilde.Rendering;

namespace Ntilde.Rendering.Tests;

// The paged atlas must hold at least as many glyphs of any one size as the old single 1024² surface did, or a
// working set between the two re-rasterizes every pass. Earlier fixes handled one page-size boundary at a time
// (oversized, half a page, a quarter); this checks every size instead. Pure packing arithmetic, no Skia surfaces.
public class AtlasPackerCapacityTests
{
    [Fact]
    public void EveryGlyphSizeFitsAtLeastAsManyAsTheOldSingleSurface()
    {
        var failures = new StringBuilder();
        int failed = 0;
        for (int width = 8; width < GlyphAtlas.AtlasSize; width++)
        {
            for (int height = 8; height < GlyphAtlas.AtlasSize; height++)
            {
                // The old surface: shelf-packed rows of padded glyphs (one-pixel gutter) across 1024².
                int old = (GlyphAtlas.AtlasSize / (width + 1)) * (GlyphAtlas.AtlasSize / (height + 1));

                var packer = new AtlasPacker();
                int fitted = 0;
                while (fitted <= old && packer.Pack(width, height, AtlasType.Alpha8) is not null) fitted++;

                if (fitted < old && failed++ < 10)
                {
                    failures.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{width}x{height}: {fitted} fit, the old surface held {old}");
                }

                Assert.True(packer.PageArea(AtlasType.Alpha8) <= AtlasPacker.PageAreaCap);
            }
        }

        Assert.True(failed == 0, $"{failed} sizes hold fewer than before:\n{failures}");
    }

    [Fact]
    public void TheBudgetStillRefusesOnceTheOldSurfacesAreaIsSpent()
    {
        var packer = new AtlasPacker();
        // 1023² padded is the whole glyph area: nothing else fits beside it, of either size.
        Assert.NotNull(packer.Pack(GlyphAtlas.AtlasSize - 1, GlyphAtlas.AtlasSize - 1, AtlasType.Alpha8));
        Assert.Null(packer.Pack(1, 1, AtlasType.Alpha8));
        Assert.NotNull(packer.Pack(1, 1, AtlasType.Color)); // each type has its own budget

        packer.Reset();
        Assert.Equal(0, packer.PageCount(AtlasType.Alpha8));
        Assert.NotNull(packer.Pack(10, 10, AtlasType.Alpha8));
    }
}
