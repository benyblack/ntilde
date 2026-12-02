using Ntilde.Rendering;
using SkiaSharp;

namespace Ntilde.Rendering.Tests;

// A batch's sprites can come from several atlas images (pages, or a page and a delta). Drawing one image at a time
// moves later sprites ahead of earlier ones, and where neighbours' ink overlaps that changes the visible colour.
public class AtlasDrawGroupingTests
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

    private static SKImage NewImage()
    {
        using var surface = SKSurface.Create(new SKImageInfo(1, 1, SKColorType.Rgba8888))!;
        return surface.Snapshot();
    }

    private static (int[] GroupOf, List<AtlasDrawGrouping.Group> Groups) Assign(SKImage?[] images, SKRect[] dest)
    {
        var groupOf = new int[images.Length];
        var groups = new List<AtlasDrawGrouping.Group>();
        AtlasDrawGrouping.Assign(images, dest, groupOf, groups);
        return (groupOf, groups);
    }

    private static SKRect Cell(int col, float overhang = 0) => new(col * 10 - overhang, 0, col * 10 + 10 + overhang, 20);

    [Fact]
    public void SpritesFromOneImageAreOneDraw()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
        using var page = NewImage();

        var (groupOf, groups) = Assign([page, page, page], [Cell(0, 3), Cell(1, 3), Cell(2, 3)]);

        Assert.Single(groups);
        Assert.Equal([0, 0, 0], groupOf);
    }

    [Fact]
    public void ASpriteThatOverlapsNothingItSkipsJoinsItsImagesEarlierDraw()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
        using var page0 = NewImage();
        using var page1 = NewImage();

        // Pages 0, 1, 0 in separate cells: drawing the third sprite before the second changes nothing.
        var (groupOf, groups) = Assign([page0, page1, page0], [Cell(0), Cell(1), Cell(3)]);

        Assert.Equal(2, groups.Count);
        Assert.Equal([0, 1, 0], groupOf);
    }

    [Fact]
    public void ASpriteThatOverlapsOneItWouldSkipKeepsBatchOrder()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
        using var page0 = NewImage();
        using var page1 = NewImage();

        // Pages 0, 1, 0 where the third glyph's ink reaches into the second's cell: it must paint after it.
        var (groupOf, groups) = Assign([page0, page1, page0], [Cell(0), Cell(1), Cell(2, overhang: 2)]);

        Assert.Equal(3, groups.Count);
        Assert.Equal([0, 1, 2], groupOf);
        Assert.Same(page0, groups[2].Image);
    }

    [Fact]
    public void AHeavilyFragmentedBatchFallsBackToPaintOrderGroups()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
        var distinct = Enumerable.Range(0, AtlasDrawGrouping.MergeWindow + 8).Select(_ => NewImage()).ToArray();
        try
        {
            // Each image's previous group is further back than the merge window by the time it recurs, so nothing
            // is looked up or moved: every sprite starts a group, in batch order.
            int count = distinct.Length * 3;
            var images = Enumerable.Range(0, count).Select(i => (SKImage?)distinct[i % distinct.Length]).ToArray();
            var dest = Enumerable.Range(0, count).Select(i => Cell(i)).ToArray();

            var (groupOf, groups) = Assign(images, dest);

            Assert.Equal(count, groups.Count);
            Assert.Equal(Enumerable.Range(0, count), groupOf);
        }
        finally
        {
            foreach (var image in distinct) image.Dispose();
        }
    }

    [Fact]
    public void ASpriteWithoutAnImageIsLeftOut()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
        using var page = NewImage();

        var (groupOf, groups) = Assign([page, null, page], [Cell(0), Cell(1), Cell(2)]);

        Assert.Single(groups);
        Assert.Equal([0, -1, 0], groupOf);
    }

    [Fact]
    public void DestinationBoundsFollowTheTransform()
    {
        var rect = SKRect.Create(5, 5, 10, 20);

        Assert.Equal(new SKRect(100, 50, 105, 60), AtlasDrawGrouping.DestinationBounds(rect, SKRotationScaleMatrix.Create(0.5f, 0, 100, 50, 0, 0)));
        // A quarter turn swaps the extents: the width vector points down, the height vector left.
        Assert.Equal(new SKRect(80, 50, 100, 60), AtlasDrawGrouping.DestinationBounds(rect, new SKRotationScaleMatrix(0, 1, 100, 50)));
    }
}
