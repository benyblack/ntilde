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
    public void AMergeThatWouldNeedTooManyOverlapChecksKeepsPaintOrder()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
        using var a = NewImage();
        using var b = NewImage();

        // One sprite of A, then a ring of B sprites whose bounds enclose the next A without any of them touching
        // it. Proving the merge safe would take more checks than allowed, so the A starts a new group instead.
        var images = new List<SKImage?> { a };
        var dest = new List<SKRect> { new(0, 0, 10, 10) };
        for (int k = 0; k <= AtlasDrawGrouping.MaxOverlapChecks; k++)
        {
            images.Add(b);
            dest.Add(new SKRect(1000, k * 10, 1010, k * 10 + 10));
        }

        images.Add(b);
        dest.Add(new SKRect(0, 2000, 10, 2010));
        images.Add(a);
        dest.Add(new SKRect(500, 500, 510, 510));

        var (groupOf, groups) = Assign(images.ToArray(), dest.ToArray());

        Assert.Equal(3, groups.Count);
        Assert.Equal(2, groupOf[^1]);

        // With fewer B sprites than the limit the same A is proved clear and joins its first group.
        var few = Assign([a, b, b, a], [new(0, 0, 10, 10), new(1000, 0, 1010, 10), new(0, 2000, 10, 2010), new(500, 500, 510, 510)]);
        Assert.Equal(2, few.Groups.Count);
        Assert.Equal(0, few.GroupOf[^1]);
    }

    [Fact]
    public void WalkingBackOverTheCandidatesOwnSpritesCountsAgainstTheBudget()
    {
        Assert.SkipUnless(SkiaAvailable, "SkiaSharp native library not available on this platform.");
        using var a = NewImage();
        using var b = NewImage();

        // A, one B whose bounds reach the next A without touching it, then a long run of A, then one more A that
        // lies inside B's bounds. Every sprite walked back over costs budget, so past the limit the last A starts a
        // new group instead of scanning the whole run; with a short run it is proved clear and joins group 0.
        static (SKImage?[] Images, SKRect[] Dest) Row(SKImage a, SKImage b, int run)
        {
            var images = new List<SKImage?> { a, b };
            var dest = new List<SKRect> { new(0, 0, 10, 10), new(0, 1000, 2000, 1010) };
            for (int k = 0; k < run; k++)
            {
                images.Add(a);
                dest.Add(new SKRect(20 + k * 10, 0, 30 + k * 10, 10));
            }

            // B's bounds are the B sprite itself here, so widen them with a second B far away.
            images.Insert(2, b);
            dest.Insert(2, new SKRect(1990, 0, 2000, 10));
            images.Add(a);
            dest.Add(new SKRect(1000, 500, 1010, 510));
            return (images.ToArray(), dest.ToArray());
        }

        var (longImages, longDest) = Row(a, b, AtlasDrawGrouping.MaxOverlapChecks + 10);
        var longRow = Assign(longImages, longDest);
        Assert.Equal(longRow.Groups.Count - 1, longRow.GroupOf[^1]);
        Assert.NotEqual(0, longRow.GroupOf[^1]);

        var (shortImages, shortDest) = Row(a, b, 5);
        var shortRow = Assign(shortImages, shortDest);
        Assert.Equal(0, shortRow.GroupOf[^1]);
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
