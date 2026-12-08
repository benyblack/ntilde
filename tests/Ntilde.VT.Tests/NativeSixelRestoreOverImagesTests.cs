namespace Ntilde.VT.Tests;

/// <summary>
/// A state restore over a buffer that already holds native SIXEL images. The buffer's own owners stay charged to the
/// 256-placement / 64 MiB budget until they are actually disposed, which is after the restore, so a restore that
/// reserved a second owner for every image could not succeed over a buffer showing more than half the budget - not even
/// for a snapshot of the very images it shows. It now succeeds whenever the snapshot fits the budget on its own, and at
/// no point is more charged than the budget allows.
/// </summary>
public sealed class NativeSixelRestoreOverImagesTests
{
    private static readonly SixelCellSize Cell = new(10, 20);

    /// <summary>One image per call, each a different source: <paramref name="n"/> columns of one sixel band.</summary>
    private static string Image(int n) => $"\x1bPq#1!{n}~\x1b\\";

    private static (TerminalBuffer Buffer, AnsiParser Parser, ProbeDecoder? Decoder) NewTarget(NativeSixelBudget budget, bool presenter)
    {
        var buffer = TerminalBuffer.CreateNativeSixelTestBuffer(20, 6, budget, Cell);
        ProbeDecoder? decoder = presenter ? new ProbeDecoder() : null;
        var parser = new AnsiParser(buffer, forceConPtyFiltering: false) { ImageDecoder = decoder, RetainSixelSources = true };
        return (buffer, parser, decoder);
    }

    /// <summary>A snapshot of <paramref name="images"/> taken from a session of its own, as a daemon's is.</summary>
    private static TerminalStateSnapshot SnapshotOf(params int[] images)
    {
        var buffer = TerminalBuffer.CreateNativeSixelTestBuffer(20, 6, new NativeSixelBudget(), Cell);
        var parser = new AnsiParser(buffer, forceConPtyFiltering: false) { RetainSixelSources = true };
        foreach (int n in images) parser.Process(Image(n) + "\r\n");
        TerminalStateSnapshot snapshot = buffer.ExportState(1000);
        snapshot.Parser = null!; // buffer-only: the parser half is not what these tests are about
        buffer.ClearImages();
        return snapshot;
    }

    private static TerminalStateSnapshot SnapshotOfItself(TerminalBuffer buffer)
    {
        TerminalStateSnapshot snapshot = buffer.ExportState(1000);
        snapshot.Parser = null!;
        return snapshot;
    }

    /// <summary>What a renderer does at a frame: disposes the retired owners no snapshot pins, which is what returns their credit.</summary>
    private static int DisposeRetired(TerminalBuffer buffer)
    {
        var retired = new List<object>();
        buffer.DrainRetiredImageHandles(retired, long.MaxValue);
        foreach (object handle in retired) ((IDisposable)handle).Dispose();
        return retired.Count;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_buffer_showing_more_than_half_the_budget_restores_a_snapshot_of_the_images_it_shows(bool presenter)
    {
        var budget = new NativeSixelBudget();
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter);
        const int count = NativeSixelBudget.MaxPlacements / 2 + 1; // 129: one more than a second owner each would allow
        for (int i = 1; i <= count; i++) parser.Process(Image(i) + "\r\n");
        Assert.Equal(count, buffer.Images.Count);
        Assert.Equal(count, budget.Usage.Placements);
        object[] owners = buffer.Images.Select(image => image.ImageHandle).ToArray();
        (int Placements, long Bytes) usage = budget.Usage;
        int decodes = decoder?.Calls ?? 0;

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOfItself(buffer));

        // Every image kept the owner it had: nothing was reserved, decoded or retired for it.
        Assert.Equal(owners, buffer.Images.Select(image => image.ImageHandle).ToArray());
        Assert.Equal(usage, budget.Usage);
        Assert.Equal(decodes, decoder?.Calls ?? 0);
        Assert.Equal(0, DisposeRetired(buffer));
        Assert.All(buffer.Images, image => Assert.False(image.AwaitsNativeAdmission));
        Assert.Equal(count, buffer.ExportState(1000).Sixels!.Count);
        buffer.ClearImages();
    }

    [Fact]
    public void A_full_budget_of_other_images_never_holds_more_than_the_budget_and_ends_with_every_raster()
    {
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n" + Image(2) + "\r\n");
        Assert.Equal(2, budget.Usage.Placements);

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(3, 4));

        // The restore succeeded; the two owners it replaced are retired but not yet disposed, so they still hold all the
        // credit, and the two new placements have their source and layout and wait for it.
        Assert.Equal(2, buffer.Images.Count);
        Assert.All(buffer.Images, image =>
        {
            Assert.True(image.AwaitsNativeAdmission);
            Assert.IsType<SixelSource>(image.ImageHandle);
            Assert.NotNull(image.NativeRaster);
        });
        Assert.Equal(2, budget.Usage.Placements);
        Assert.Equal(2, decoder!.Calls);
        Assert.Equal(0, buffer.AdmitAwaitingNativeSixels(decoder)); // no credit yet: nothing changes, and it can be asked again

        // The renderer's next frame disposes the old owners, and the waiting placements get theirs.
        Assert.Equal(2, DisposeRetired(buffer));
        Assert.Equal(0, budget.Usage.Placements);
        Assert.True(buffer.HasNativeSixelsAwaitingAdmission);
        Assert.Equal(2, buffer.AdmitAwaitingNativeSixels(decoder));
        Assert.False(buffer.HasNativeSixelsAwaitingAdmission); // a host that re-arms a drain while this holds stops here
        Assert.All(buffer.Images, image =>
        {
            Assert.False(image.AwaitsNativeAdmission);
            Assert.IsType<ProbeImage>(image.ImageHandle);
        });
        Assert.Equal(2, budget.Usage.Placements);
        Assert.Equal(4, decoder.Calls);
        Assert.Equal(0, buffer.AdmitAwaitingNativeSixels(decoder));
        Assert.All(buffer.ExportState(1000).Sixels!, state => Assert.False(state.SourceOnly));
        buffer.ClearImages();
    }

    [Fact]
    public void A_headless_destination_has_every_raster_when_the_restore_returns()
    {
        // Its replaced owners are disposed as the import leaves its locks, so the credit is back before Restore returns.
        var budget = new NativeSixelBudget(maxPlacements: 1);
        (TerminalBuffer buffer, AnsiParser parser, _) = NewTarget(budget, presenter: false);
        parser.Process(Image(1) + "\r\n");
        object old = Assert.Single(buffer.Images).ImageHandle;

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(2));

        TerminalImage image = Assert.Single(buffer.Images);
        Assert.NotSame(old, image.ImageHandle);
        Assert.IsAssignableFrom<INativeSixelImage>(image.ImageHandle);
        Assert.False(image.AwaitsNativeAdmission);
        Assert.Equal(1, budget.Usage.Placements);
        buffer.ClearImages();
    }

    [Fact]
    public void A_shown_image_keeps_its_owner_and_the_credit_left_goes_to_the_newest_of_the_others()
    {
        var budget = new NativeSixelBudget(maxPlacements: 3);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n" + Image(2) + "\r\n");
        object shown = buffer.Images[1].ImageHandle; // image 2, which the snapshot also has

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(2, 3, 4));

        Assert.Equal(3, buffer.Images.Count);
        Assert.Same(shown, buffer.Images[0].ImageHandle);              // adopted: no second owner
        Assert.True(buffer.Images[1].AwaitsNativeAdmission);           // image 3: image 1's owner still holds its credit
        Assert.IsType<ProbeImage>(buffer.Images[2].ImageHandle);       // image 4, the newest, took the one credit left
        Assert.Equal(3, budget.Usage.Placements);
        Assert.Equal(3, decoder!.Calls);

        Assert.Equal(1, DisposeRetired(buffer));                       // image 1's owner
        Assert.Equal(1, buffer.AdmitAwaitingNativeSixels(decoder));
        Assert.All(buffer.Images, image => Assert.IsType<ProbeImage>(image.ImageHandle));
        Assert.Equal(3, budget.Usage.Placements);
        buffer.ClearImages();
    }

    [Fact]
    public void A_snapshot_that_exceeds_the_budget_on_its_own_is_refused_before_any_effect()
    {
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process("held" + Image(1) + "\r\n");
        TerminalImage held = Assert.Single(buffer.Images);
        (int Placements, long Bytes) usage = budget.Usage;
        int retained = buffer.SixelSources.RetainedChars;

        Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2, 3)));

        Assert.Same(held, Assert.Single(buffer.Images));
        Assert.IsType<ProbeImage>(held.ImageHandle);
        Assert.Equal(usage, budget.Usage);
        Assert.Equal(retained, buffer.SixelSources.RetainedChars);
        Assert.Equal(1, decoder!.Calls);
        Assert.Equal(0, DisposeRetired(buffer));
        buffer.ClearImages();
    }

    [Fact]
    public void A_restore_refused_after_an_owner_was_adopted_leaves_that_owner_with_the_placement_that_shows_it()
    {
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalImage held = Assert.Single(buffer.Images);
        var owner = Assert.IsType<ProbeImage>(held.ImageHandle);

        // Image 2 is staged first (newest first), image 1 is adopted, and then the host's decoder fails on image 2.
        decoder!.Throw = true;
        Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2)));

        Assert.Same(held, Assert.Single(buffer.Images));
        Assert.Same(owner, held.ImageHandle);
        Assert.False(owner.Disposed);
        Assert.NotNull(held.SixelSource!.Data);
        decoder.Throw = false;
        buffer.ClearImages();
    }

    [Fact]
    public void A_placement_the_stream_itself_could_not_get_credit_for_is_not_given_a_raster_later()
    {
        // Only what a restore deferred is admitted afterwards. A placement parsed without credit stays as the stream
        // left it, and so does one a snapshot reports as source-only.
        var budget = new NativeSixelBudget(maxPlacements: 1);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n" + Image(2) + "\r\n");
        Assert.IsType<SixelSource>(buffer.Images[1].ImageHandle);
        buffer.ClearImages();
        Assert.Equal(1, DisposeRetired(buffer));

        Assert.Equal(0, buffer.AdmitAwaitingNativeSixels(decoder));
        Assert.Equal(1, decoder!.Calls);
    }

    [Fact]
    public void A_headless_destination_is_not_refused_for_scratch_its_owners_give_back_at_once()
    {
        // The check that a set fits the budget on its own has to peak where the destination's owners do. A renderer's
        // deferred owner keeps its decoder scratch until it decodes; a headless source owner returns it as it is
        // created, so the same three images peak lower there, and a budget between the two takes them headless only.
        static (long Live, long Scratch) Charge(int columns)
        {
            long pixels = columns * 6L; // one sixel band
            return (pixels * sizeof(uint), pixels * sizeof(ushort) + (SixelGeometry.DefaultMaxPaletteRegister + 1L) * sizeof(uint));
        }

        long allLive = Charge(100).Live + Charge(101).Live + Charge(102).Live;
        long headlessPeak = allLive + Charge(102).Scratch;
        TerminalStateSnapshot snapshot = SnapshotOf(100, 101, 102);

        var headlessBudget = new NativeSixelBudget(maxBytes: headlessPeak);
        (TerminalBuffer headless, AnsiParser headlessParser, _) = NewTarget(headlessBudget, presenter: false);
        TerminalStateTransfer.Restore(headless, headlessParser, snapshot);
        Assert.Equal(3, headless.Images.Count);
        Assert.All(headless.Images, image => Assert.IsAssignableFrom<INativeSixelImage>(image.ImageHandle));
        Assert.Equal((3, allLive), headlessBudget.Usage);

        (TerminalBuffer renderer, AnsiParser rendererParser, ProbeDecoder? decoder) = NewTarget(new NativeSixelBudget(maxBytes: headlessPeak), presenter: true);
        Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(renderer, rendererParser, snapshot));
        Assert.Equal(0, decoder!.Calls);
        headless.ClearImages();
    }

    [Fact]
    public void A_headless_destination_reserves_in_stream_order_as_its_exporter_did()
    {
        // A headless owner returns its scratch at once, so what a set peaks at depends on the order: one large raster
        // followed by small ones peaks at the large one's own reservation, while the reverse would need its scratch on
        // top of everything else. The exporter held the set in stream order, so that is the order it must fit in.
        long pixels = 200 * 6L;
        long largeAlone = pixels * sizeof(uint) + pixels * sizeof(ushort) + (SixelGeometry.DefaultMaxPaletteRegister + 1L) * sizeof(uint);
        var budget = new NativeSixelBudget(maxBytes: largeAlone);
        (TerminalBuffer buffer, AnsiParser parser, _) = NewTarget(budget, presenter: false);

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(200, 10, 11));

        Assert.Equal(3, buffer.Images.Count);
        Assert.All(buffer.Images, image => Assert.IsAssignableFrom<INativeSixelImage>(image.ImageHandle));
        buffer.ClearImages();
    }

    [Fact]
    public void A_headless_set_keeps_its_order_when_an_outgoing_owner_makes_its_first_placement_wait()
    {
        // The large raster comes first and finds no credit while the outgoing owner holds some. Were the small ones
        // behind it reserved meanwhile, their charges would leave no room for its scratch once the credit is back.
        long pixels = 200 * 6L;
        long largeAlone = pixels * sizeof(uint) + pixels * sizeof(ushort) + (SixelGeometry.DefaultMaxPaletteRegister + 1L) * sizeof(uint);
        var budget = new NativeSixelBudget(maxBytes: largeAlone);
        (TerminalBuffer buffer, AnsiParser parser, _) = NewTarget(budget, presenter: false);
        parser.Process(Image(5) + "\r\n");

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(200, 10, 11));

        Assert.Equal(3, buffer.Images.Count);
        Assert.All(buffer.Images, image => Assert.IsAssignableFrom<INativeSixelImage>(image.ImageHandle));
        Assert.False(buffer.HasNativeSixelsAwaitingAdmission);
        buffer.ClearImages();
    }

    [Fact]
    public void A_kept_owners_source_takes_its_place_in_the_snapshots_eviction_order()
    {
        // The destination shows image 2; the snapshot has image 1 and then image 2. Retention evicts the oldest
        // source first, which must be image 1's although image 2's was committed long before this restore.
        (TerminalBuffer buffer, AnsiParser parser, _) = NewTarget(new NativeSixelBudget(), presenter: true);
        parser.Process(Image(2) + "\r\n");
        SixelSource kept = buffer.Images[0].SixelSource!;

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2));

        Assert.Same(kept, buffer.Images[1].SixelSource);
        Assert.True(buffer.SixelSources.IsOlderForTest(buffer.Images[0].SixelSource!, kept));
        buffer.ClearImages();
    }

    [Fact]
    public void A_headless_placement_waiting_on_a_pinned_owner_gets_its_raster_when_the_pin_ends()
    {
        var budget = new NativeSixelBudget(maxPlacements: 1);
        (TerminalBuffer buffer, AnsiParser parser, _) = NewTarget(budget, presenter: false);
        parser.Process(Image(1) + "\r\n");
        int pin = buffer.BeginSnapshotSession(); // a capture in flight: what it copied may not be disposed under it

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(2));
        Assert.True(Assert.Single(buffer.Images).AwaitsNativeAdmission);
        Assert.Equal(1, budget.Usage.Placements); // the replaced owner, still charged

        buffer.EndSnapshotSession(pin); // disposes it, which returns the credit, and nothing else will ask again

        TerminalImage image = Assert.Single(buffer.Images);
        Assert.False(image.AwaitsNativeAdmission);
        Assert.IsAssignableFrom<INativeSixelImage>(image.ImageHandle);
        Assert.Equal(1, budget.Usage.Placements);
        Assert.False(buffer.HasNativeSixelsAwaitingAdmission);
        buffer.ClearImages();
    }

    [Fact]
    public void An_image_exported_while_it_waits_for_credit_is_still_owed_its_raster()
    {
        var budget = new NativeSixelBudget(maxPlacements: 1);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(2));
        Assert.True(Assert.Single(buffer.Images).AwaitsNativeAdmission);

        // Not a source-only placement: an importer with credit gives it an owner.
        TerminalStateSnapshot exported = SnapshotOfItself(buffer);
        Assert.False(Assert.Single(exported.Sixels!).SourceOnly);
        (TerminalBuffer other, AnsiParser otherParser, _) = NewTarget(new NativeSixelBudget(), presenter: true);
        TerminalStateTransfer.Restore(other, otherParser, exported);
        Assert.IsType<ProbeImage>(Assert.Single(other.Images).ImageHandle);

        other.ClearImages();
        buffer.ClearImages();
        Assert.NotNull(decoder);
    }

    [Fact]
    public void A_second_admission_arriving_while_one_runs_does_not_wrap_the_same_source_twice()
    {
        // A restore on a stream thread and a renderer's call can ask together. Two passes over one waiting placement
        // would each wrap its source in an owner, and disposing the loser's would release the source the winner shows.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n" + Image(2) + "\r\n");
        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(3, 4));
        Assert.Equal(2, DisposeRetired(buffer));
        Assert.Equal(2, decoder!.Calls);

        // The other caller arrives while the first is inside the host's decoder, and has returned before it leaves.
        int fromTheOther = -1;
        decoder.DuringDecode = () =>
        {
            decoder.DuringDecode = null;
            var other = new Thread(() => fromTheOther = buffer.AdmitAwaitingNativeSixels(decoder));
            other.Start();
            other.Join();
        };

        Assert.Equal(2, buffer.AdmitAwaitingNativeSixels(decoder));

        Assert.Equal(0, fromTheOther);                       // it did not wait, and decoded nothing itself
        Assert.Equal(4, decoder.Calls);                      // one owner per waiting placement, no more
        Assert.Equal(2, budget.Usage.Placements);
        Assert.Equal(0, DisposeRetired(buffer));             // no losing owner was retired
        Assert.All(buffer.Images, image =>
        {
            Assert.IsType<ProbeImage>(image.ImageHandle);
            Assert.NotNull(image.SixelSource!.Data);         // every shown image still has its source
        });
        Assert.Equal(2, buffer.ExportState(1000).Sixels!.Count);
        buffer.ClearImages();
    }

    private sealed class ProbeDecoder : IImageDecoder, INativeSixelDecoder
    {
        internal int Calls;
        internal bool Throw;
        internal Action? DuringDecode;

        public INativeSixelImage? DecodeNativeSixel(SixelSource source, NativeSixelAllocation allocation)
        {
            if (Throw) throw new InvalidOperationException("unknown native resources");
            Calls++;
            DuringDecode?.Invoke();
            return new ProbeImage(source, allocation);
        }

        public object? DecodeSixel(string data, out int width, out int height) { width = height = 0; return null; }
        public object? DecodeImageBytes(byte[] data, out int width, out int height) => DecodeSixel(string.Empty, out width, out height);
        public object? DecodeRawImage(byte[] data, int bpp, int width, int height, out int w, out int h) => DecodeSixel(string.Empty, out w, out h);
    }

    /// <summary>A renderer's owner: VT never disposes it, and its credit returns only when the host does.</summary>
    private sealed class ProbeImage(SixelSource source, NativeSixelAllocation allocation) : INativeSixelImage
    {
        internal bool Disposed;
        public SixelSource Source => source;
        public NativeSixelAllocation Allocation => allocation;
        public bool NeedsSource => true;
        public bool IsMaterialized => false;
        public NativeSixelDecodeState DecodeState => Disposed ? NativeSixelDecodeState.Disposed : NativeSixelDecodeState.Pending;

        public void Dispose()
        {
            Disposed = true;
            source.Dispose();
            allocation.Owner.CompleteDisposal(allocation);
        }
    }
}
