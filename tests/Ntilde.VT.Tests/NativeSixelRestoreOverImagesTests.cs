namespace Ntilde.VT.Tests;

/// <summary>
/// A state restore over a buffer that already holds native SIXEL images. The buffer's own owners stay charged to the
/// 256-placement / 64 MiB budget until they are actually disposed, which is after the restore, so a restore that
/// reserved a second owner for every image could not succeed over a buffer showing more than half the budget - not even
/// for a snapshot of the very images it shows. An image the buffer already shows now keeps the owner it has: nothing is
/// reserved or decoded for it. An image it does not show is reserved as before, and refused as before without credit.
/// </summary>
public sealed class NativeSixelRestoreOverImagesTests
{
    private static readonly SixelCellSize Cell = new(10, 20);

    /// <summary>One image per call, each a different source: <paramref name="n"/> columns of one sixel band.</summary>
    private static string Image(int n) => $"\x1bPq#1!{n}~\x1b\\";

    /// <summary>What a buffer retains of <see cref="Image"/>: the text between the DCS introducer and its terminator.</summary>
    private static string Source(int n) => $"q#1!{n}~";

    private static (TerminalBuffer Buffer, AnsiParser Parser, ProbeDecoder? Decoder) NewTarget(NativeSixelBudget budget, bool presenter, int cols = 20)
    {
        var buffer = TerminalBuffer.CreateNativeSixelTestBuffer(cols, 6, budget, Cell);
        ProbeDecoder? decoder = presenter ? new ProbeDecoder() : null;
        var parser = new AnsiParser(buffer, forceConPtyFiltering: false) { ImageDecoder = decoder, RetainSixelSources = true };
        return (buffer, parser, decoder);
    }

    /// <summary>A snapshot of <paramref name="images"/> taken from a session of its own, as a daemon's is.</summary>
    private static TerminalStateSnapshot SnapshotOf(params int[] images) => SnapshotOf(20, images);

    private static TerminalStateSnapshot SnapshotOf(int cols, int[] images)
    {
        var buffer = TerminalBuffer.CreateNativeSixelTestBuffer(cols, 6, new NativeSixelBudget(), Cell);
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
        SixelSource?[] sources = buffer.Images.Select(image => image.SixelSource).ToArray();
        (int Placements, long Bytes) usage = budget.Usage;
        int retained = buffer.SixelSources.RetainedChars;
        int decodes = decoder?.Calls ?? 0;

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOfItself(buffer));

        // Every image kept the owner and the source it had: nothing was reserved, decoded or retired for it.
        Assert.Equal(owners, buffer.Images.Select(image => image.ImageHandle).ToArray());
        Assert.Equal(sources, buffer.Images.Select(image => image.SixelSource).ToArray());
        Assert.Equal(usage, budget.Usage);
        Assert.Equal(retained, buffer.SixelSources.RetainedChars);
        Assert.Equal(decodes, decoder?.Calls ?? 0);
        Assert.Equal(0, DisposeRetired(buffer));
        Assert.Equal(count, buffer.ExportState(1000).Sixels!.Count);
        Assert.All(buffer.ExportState(1000).Sixels!, state => Assert.False(state.SourceOnly));
        buffer.ClearImages();
    }

    [Fact]
    public void A_restore_can_be_repeated_over_the_owners_it_kept()
    {
        // What a pane goes through in a long flood: one resync after another, each over the result of the last.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n" + Image(2) + "\r\n");
        object[] owners = buffer.Images.Select(image => image.ImageHandle).ToArray();

        for (int round = 0; round < 5; round++) TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2));

        Assert.Equal(owners, buffer.Images.Select(image => image.ImageHandle).ToArray());
        Assert.Equal(2, budget.Usage.Placements);
        Assert.Equal(2, decoder!.Calls);
        Assert.Equal(0, DisposeRetired(buffer));
        buffer.ClearImages();
    }

    [Fact]
    public void A_shown_image_keeps_its_owner_and_an_image_not_shown_is_reserved_and_decoded()
    {
        var budget = new NativeSixelBudget(maxPlacements: 3);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n" + Image(9) + "\r\n");
        object keptOwner = buffer.Images[0].ImageHandle;
        object dropped = buffer.Images[1].ImageHandle;
        Assert.Equal(2, decoder!.Calls);

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2));

        Assert.Equal(2, buffer.Images.Count);
        Assert.Same(keptOwner, buffer.Images[0].ImageHandle);
        Assert.IsType<ProbeImage>(buffer.Images[1].ImageHandle);
        Assert.NotSame(dropped, buffer.Images[1].ImageHandle);
        Assert.Equal(3, decoder.Calls);                 // image 2 only
        Assert.Equal(3, budget.Usage.Placements);       // image 9's owner is retired, and charged until it is disposed
        Assert.Equal(1, DisposeRetired(buffer));
        Assert.True(((ProbeImage)dropped).Disposed);
        Assert.False(((ProbeImage)keptOwner).Disposed);
        Assert.Equal(2, budget.Usage.Placements);
        buffer.ClearImages();
    }

    [Fact]
    public void Images_the_buffer_does_not_show_are_still_refused_before_any_effect_when_its_owners_leave_no_credit()
    {
        // Unchanged: nothing is kept here, so the second owners need credit the first ones still hold.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process("held" + Image(1) + "\r\n" + Image(2) + "\r\n");
        TerminalImage[] held = buffer.Images.ToArray();
        (int Placements, long Bytes) usage = budget.Usage;
        int retained = buffer.SixelSources.RetainedChars;

        Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(3, 4)));

        Assert.Equal(held, buffer.Images.ToArray());
        Assert.All(held, image => Assert.IsType<ProbeImage>(image.ImageHandle));
        Assert.Equal(usage, budget.Usage);
        Assert.Equal(retained, buffer.SixelSources.RetainedChars);
        Assert.Equal(2, decoder!.Calls);
        Assert.Equal(0, DisposeRetired(buffer));
        buffer.ClearImages();
    }

    [Fact]
    public void A_restore_refused_after_an_owner_was_kept_leaves_that_owner_with_the_placement_that_shows_it()
    {
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalImage held = Assert.Single(buffer.Images);
        var owner = Assert.IsType<ProbeImage>(held.ImageHandle);

        // Image 1 is kept, and then the host's decoder fails on image 2.
        decoder!.Throw = true;
        Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2)));

        Assert.Same(held, Assert.Single(buffer.Images));
        Assert.Same(owner, held.ImageHandle);
        Assert.False(owner.Disposed);
        Assert.NotNull(held.SixelSource!.Data);
        decoder.Throw = false;

        // ... and the buffer restores as usual afterwards.
        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));
        Assert.Same(owner, Assert.Single(buffer.Images).ImageHandle);
        buffer.ClearImages();
    }

    [Fact]
    public void Two_placements_of_one_image_each_keep_an_owner_the_oldest_taking_the_oldest()
    {
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n" + Image(1) + "\r\n"); // the same text twice: two owners, two sources
        object[] owners = buffer.Images.Select(image => image.ImageHandle).ToArray();
        Assert.NotSame(owners[0], owners[1]);

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 1));

        Assert.Equal(owners, buffer.Images.Select(image => image.ImageHandle).ToArray());
        Assert.Equal(2, decoder!.Calls);
        Assert.Equal(2, budget.Usage.Placements);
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
    public void An_owner_that_leaves_the_buffer_while_the_host_decodes_is_not_kept_and_its_placement_comes_back_without_a_raster()
    {
        // The host's decoder is a yield between staging and the commit. Here it clears the destination's images, so the
        // owner staged for image 1 is retired by the time the import commits: it must not be published again.
        var budget = new NativeSixelBudget(maxPlacements: 3);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        var owner = Assert.IsType<ProbeImage>(Assert.Single(buffer.Images).ImageHandle);
        decoder!.DuringDecode = buffer.ClearImages;

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2));
        decoder.DuringDecode = null;

        Assert.Equal(2, buffer.Images.Count);
        TerminalImage first = buffer.Images[0];
        Assert.NotSame(owner, first.ImageHandle);
        Assert.IsType<SixelSource>(first.ImageHandle);           // its source and its layout, no raster
        Assert.Equal(Source(1), first.SixelSource!.Data);
        Assert.NotNull(first.NativeRaster);
        Assert.IsType<ProbeImage>(buffer.Images[1].ImageHandle); // image 2 was decoded as usual
        Assert.True(buffer.ExportState(1000).Sixels![0].SourceOnly);
        DisposeRetired(buffer);
        Assert.True(owner.Disposed);
        Assert.Equal(1, budget.Usage.Placements);
        buffer.ClearImages();
    }

    [Fact]
    public void A_kept_owners_source_expiring_while_the_host_decodes_is_not_read_as_a_changed_snapshot()
    {
        var budget = new NativeSixelBudget(maxPlacements: 3);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalImage shown = Assert.Single(buffer.Images);
        SixelSource source = shown.SixelSource!;
        decoder!.DuringDecode = source.Dispose; // retention let go of it under the callback

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2)); // not refused: the snapshot did not change
        decoder.DuringDecode = null;

        Assert.Equal(2, buffer.Images.Count);
        Assert.IsType<SixelSource>(buffer.Images[0].ImageHandle); // an owner without its source is not kept
        Assert.Equal(Source(1), buffer.Images[0].SixelSource!.Data);
        Assert.IsType<ProbeImage>(buffer.Images[1].ImageHandle);
        DisposeRetired(buffer);
        buffer.ClearImages();
    }

    [Fact]
    public void A_snapshot_of_another_geometry_keeps_no_owner()
    {
        // A whole Restore resizes the destination between staging and the commit; nothing is kept across that.
        var budget = new NativeSixelBudget(maxPlacements: 3);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        object old = Assert.Single(buffer.Images).ImageHandle;

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(30, [1]));

        Assert.Equal(30, buffer.Cols);
        TerminalImage image = Assert.Single(buffer.Images);
        Assert.NotSame(old, image.ImageHandle);
        Assert.IsType<ProbeImage>(image.ImageHandle);
        Assert.Equal(2, decoder!.Calls);
        Assert.Equal(1, DisposeRetired(buffer));
        Assert.Equal(1, budget.Usage.Placements);
        buffer.ClearImages();
    }

    [Fact]
    public void A_kept_source_is_not_what_a_new_placements_source_evicts()
    {
        // Retention holds two sources: the shown image's, the oldest, and one that no placement of the snapshot shows.
        // The snapshot has a new image first and the shown one second. Committing the new image's source must evict
        // the other one, not the source of the owner that is being kept.
        var buffer = TerminalBuffer.CreateNativeSixelTestBuffer(20, 6, new NativeSixelBudget(), Cell, new SixelSourceBudget(maxSources: 2));
        var decoder = new ProbeDecoder();
        var parser = new AnsiParser(buffer, forceConPtyFiltering: false) { ImageDecoder = decoder, RetainSixelSources = true };
        parser.Process(Image(2) + "\r\n");
        TerminalImage shown = Assert.Single(buffer.Images);
        SixelSource kept = shown.SixelSource!;
        SixelSource other = buffer.SixelSources.Retain("q@");

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2));

        Assert.Equal(2, buffer.Images.Count);
        Assert.Same(shown.ImageHandle, buffer.Images[1].ImageHandle);
        Assert.Same(kept, buffer.Images[1].SixelSource);
        Assert.Equal(Source(2), kept.Data);                // still retained
        Assert.Null(other.Data);                           // this is the one that went
        Assert.Equal(Source(1), buffer.Images[0].SixelSource!.Data);
        Assert.True(buffer.SixelSources.IsOlderForTest(buffer.Images[0].SixelSource!, kept));
        Assert.Equal(2, buffer.ExportState(1000).Sixels!.Count); // and the buffer exports
        buffer.ClearImages();
    }

    [Fact]
    public void An_owner_whose_source_another_placement_also_holds_is_not_kept()
    {
        // The second placement lets go of the source when the import clears it. An owner kept over that would be left
        // without its text, and the next export would fail: so it is not kept, and the image is decoded anew.
        var budget = new NativeSixelBudget(maxPlacements: 3);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalImage shown = Assert.Single(buffer.Images);
        SixelSource shared = shown.SixelSource!;
        buffer.AddImage(new TerminalImage(shared, 0, 3, 1, 1) { IsSixelImage = true }); // its handle is the same source
        Assert.Equal(2, buffer.Images.Count);

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));

        TerminalImage image = Assert.Single(buffer.Images);
        Assert.NotSame(shown.ImageHandle, image.ImageHandle);
        Assert.NotSame(shared, image.SixelSource);
        Assert.Equal(Source(1), image.SixelSource!.Data);
        Assert.Equal(2, decoder!.Calls);
        Assert.Single(buffer.ExportState(1000).Sixels!); // the buffer exports
        DisposeRetired(buffer);
        buffer.ClearImages();
    }

    [Fact]
    public void An_owner_whose_source_was_retired_is_not_kept_although_it_still_has_its_text()
    {
        // A source retired with something else that held it keeps its text until that is disposed, and loses it then.
        // An owner kept over it would be left without its text at a later drain.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalImage shown = Assert.Single(buffer.Images);
        SixelSource retired = shown.SixelSource!;
        buffer.SixelSources.Retire(retired);
        Assert.NotNull(retired.Data);
        Assert.False(buffer.SixelSources.IsLive(retired));

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));

        TerminalImage image = Assert.Single(buffer.Images);
        Assert.NotSame(shown.ImageHandle, image.ImageHandle);
        Assert.NotSame(retired, image.SixelSource);
        Assert.True(buffer.SixelSources.IsLive(image.SixelSource!));
        Assert.Equal(2, decoder!.Calls);
        DisposeRetired(buffer);
        Assert.Single(buffer.ExportState(1000).Sixels!); // and it still exports after the drain
        buffer.ClearImages();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void An_owner_the_decoder_would_not_make_now_is_not_kept(int maxPlacements)
    {
        // The host's limits can change after an image was decoded. An owner it would refuse to make now is not kept:
        // the image goes through the decoder as it would over an empty buffer, with the same outcome.
        var budget = new NativeSixelBudget(maxPlacements: maxPlacements);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalImage shown = Assert.Single(buffer.Images);
        decoder!.AcceptExisting = false;

        if (maxPlacements == 1)
        {
            // No credit for a second owner while the first is charged: refused, with no effect.
            Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1)));
            Assert.Same(shown, Assert.Single(buffer.Images));
            Assert.Equal(1, decoder.Calls);
        }
        else
        {
            TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));
            Assert.NotSame(shown.ImageHandle, Assert.Single(buffer.Images).ImageHandle);
            Assert.Equal(2, decoder.Calls);
            DisposeRetired(buffer);
        }

        buffer.ClearImages();
    }

    [Fact]
    public void A_decoder_that_cannot_own_a_bounded_raster_keeps_no_owner_and_is_refused_as_before()
    {
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, _) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalImage shown = Assert.Single(buffer.Images);
        parser.ImageDecoder = new UnboundedDecoder();

        Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1)));

        Assert.Same(shown, Assert.Single(buffer.Images));
        buffer.ClearImages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_owner_of_the_other_kind_is_not_kept(bool populatedHeadless)
    {
        // A headless source owner never shows pixels. A buffer filled without a decoder and restored with one must come
        // back with owners the decoder made, or its images would stay blank; and the other way round.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, _) = NewTarget(budget, presenter: !populatedHeadless);
        parser.Process(Image(1) + "\r\n");
        object old = Assert.Single(buffer.Images).ImageHandle;
        Assert.Equal(populatedHeadless, old is not ProbeImage);

        var decoder = populatedHeadless ? new ProbeDecoder() : null;
        parser.ImageDecoder = decoder;
        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));

        object now = Assert.Single(buffer.Images).ImageHandle;
        Assert.NotSame(old, now);
        Assert.Equal(populatedHeadless, now is ProbeImage);
        Assert.Equal(populatedHeadless ? 1 : 0, decoder?.Calls ?? 0);
        DisposeRetired(buffer);
        Assert.Equal(1, budget.Usage.Placements);
        buffer.ClearImages();
    }

    [Fact]
    public void An_owner_a_retained_Kitty_image_also_holds_is_not_kept()
    {
        // A host decoder may hand out one handle for two protocols. The import releases the retained Kitty images, which
        // queues a handle no placement shows for disposal: an owner kept under its new placement must not be in that queue.
        var budget = new NativeSixelBudget(maxPlacements: 3); // the shared handle's two holders, and the owner the restore reserves
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.AllowNonSixelImages = true;
        parser.AllowNativeKittyGraphics = true;
        parser.Process(Image(1) + "\r\n");
        var shared = Assert.IsType<ProbeImage>(Assert.Single(buffer.Images).ImageHandle);
        decoder!.KittyHandle = shared;
        parser.Process("\x1b_Ga=t,i=7,f=24,s=1,v=1;AAAA\x1b\\"); // transmit only: retained, shown by no placement
        Assert.Equal(1, decoder.KittyDecodes);

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));

        TerminalImage image = Assert.Single(buffer.Images);
        Assert.NotSame(shared, image.ImageHandle);          // reserved and decoded anew
        Assert.IsType<ProbeImage>(image.ImageHandle);
        Assert.Equal(2, decoder.Calls);
        DisposeRetired(buffer);
        Assert.False(((ProbeImage)image.ImageHandle).Disposed); // the image the buffer shows was not what the drain disposed
        Assert.NotNull(image.SixelSource!.Data);
        buffer.ClearImages();
    }

    [Theory]
    [InlineData(false, false)] // the source itself is the Kitty image's handle, and that image was deleted
    [InlineData(false, true)]  // the same, still retained
    [InlineData(true, false)]  // a wrapper around the source is the Kitty image's handle, and that image was deleted
    [InlineData(true, true)]   // the same, still retained
    public void An_owner_whose_source_a_Kitty_handle_also_holds_is_not_kept(bool wrapped, bool retained)
    {
        // A host decoder may hand out the source of a SIXEL image, or a wrapper around it, as another image's handle.
        // When that handle is released the source goes with it, at the next drain: an owner kept over the source
        // would then have lost its text, and the next export would be refused.
        var budget = new NativeSixelBudget(maxPlacements: 3);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.AllowNonSixelImages = true;
        parser.AllowNativeKittyGraphics = true;
        parser.Process(Image(1) + "\r\n");
        TerminalImage shown = Assert.Single(buffer.Images);
        SixelSource shared = shown.SixelSource!;
        decoder!.KittyHandle = wrapped ? new SourceWrapper(shared) : shared;
        parser.Process("\x1b_Ga=t,i=7,f=24,s=1,v=1;AAAA\x1b\\"); // transmit only: retained, shown by no placement
        Assert.Equal(1, decoder.KittyDecodes);
        if (!retained) parser.Process("\x1b_Ga=d,d=I,i=7\x1b\\"); // deleted: its handle now waits for the drain

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));

        TerminalImage image = Assert.Single(buffer.Images);
        Assert.NotSame(shown.ImageHandle, image.ImageHandle); // reserved and decoded anew
        Assert.NotSame(shared, image.SixelSource);
        Assert.Equal(2, decoder.Calls);
        DisposeRetired(buffer);
        Assert.NotNull(image.SixelSource!.Data);
        Assert.Single(buffer.ExportState(1000).Sixels!); // and it still exports after the drain
        buffer.ClearImages();
    }

    [Fact]
    public void A_handle_disposed_after_its_handoff_is_not_asked_for_its_source()
    {
        // Once a handle is handed to its disposer it is the host's, and may refuse to be read. Which source it held
        // was noted when it was queued, so an unrelated disposed wrapper neither fails the restore nor stops the keep.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.AllowNonSixelImages = true;
        parser.AllowNativeKittyGraphics = true;
        parser.Process(Image(1) + "\r\n");
        object shown = Assert.Single(buffer.Images).ImageHandle;
        var unrelated = new SourceWrapper(buffer.SixelSources.CreateProvisional(Source(9)));
        decoder!.KittyHandle = unrelated;
        parser.Process("\x1b_Ga=t,i=7,f=24,s=1,v=1;AAAA\x1b\\");
        parser.Process("\x1b_Ga=d,d=I,i=7\x1b\\");
        Assert.Equal(1, DisposeRetired(buffer));
        Assert.Throws<ObjectDisposedException>(() => unrelated.Source);

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));

        Assert.Same(shown, Assert.Single(buffer.Images).ImageHandle);
        Assert.Equal(1, decoder.Calls);
        GC.KeepAlive(unrelated); // reachable throughout, so its lifetime record was there to be read
        buffer.ClearImages();
    }

    [Fact]
    public void An_owner_retired_while_the_decoder_is_asked_is_not_disposed_before_the_last_answer()
    {
        // The decoder is asked outside VT locks, so the buffer can change under it: here the first answer clears the
        // images and drains what was retired. The owners still to be asked about must not be disposed meanwhile.
        var budget = new NativeSixelBudget(maxPlacements: 4);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n" + Image(2) + "\r\n");
        ProbeImage[] owners = buffer.Images.Select(image => (ProbeImage)image.ImageHandle).ToArray();
        TerminalStateSnapshot snapshot = SnapshotOf(1, 2);
        int asked = 0, drainedWhileAsked = 0;
        bool askedAboutADisposedOwner = false;
        decoder!.DuringAccept = existing =>
        {
            askedAboutADisposedOwner |= ((ProbeImage)existing).Disposed;
            if (asked++ > 0) return;
            buffer.ClearImages();
            drainedWhileAsked = DisposeRetired(buffer);
        };

        TerminalStateTransfer.Restore(buffer, parser, snapshot);

        Assert.Equal(2, asked);
        Assert.Equal(0, drainedWhileAsked);
        Assert.False(askedAboutADisposedOwner);
        // Neither owner is in the buffer any more, so neither is kept: both placements come back with their sources.
        Assert.Equal(2, buffer.Images.Count);
        Assert.All(buffer.Images, image => Assert.DoesNotContain(image.ImageHandle, owners));
        Assert.Equal(2, DisposeRetired(buffer)); // and the owners go once the asking is over
        Assert.All(owners, owner => Assert.True(owner.Disposed));
        Assert.Equal(2, buffer.ExportState(1000).Sixels!.Count);
        buffer.ClearImages();
    }

    [Fact]
    public void A_staged_owner_whose_disposal_fails_part_way_is_still_queued_for_a_retry()
    {
        // A refused import disposes what it staged. An owner whose disposal throws is queued for a retry with its
        // charge, and the refusal reported stays the original one, even if that owner no longer answers for its source.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        decoder!.FailDisposal = true;
        decoder.DuringDecode = () =>
        {
            if (decoder.Calls == 2) throw new InvalidOperationException("the second decode");
        };

        var refusal = Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1, 2)));

        Assert.Equal("the second decode", refusal.Message);
        Assert.Empty(buffer.Images);
        var retired = new List<object>();
        buffer.DrainRetiredImageHandles(retired, long.MaxValue);
        var queued = Assert.IsType<ProbeImage>(Assert.Single(retired));
        Assert.Throws<ObjectDisposedException>(() => queued.Source);
        Assert.Equal(2, budget.Usage.Placements); // still charged until its disposal completes
        queued.FailDisposal = false;
        queued.Dispose();
        Assert.Equal(1, budget.Usage.Placements); // what is left is the failed decode's, kept because what it owns is unknown
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the wrapper itself is gone by the restore: what it started is known by the source, not by it
    public void An_owner_whose_source_a_rejected_handle_is_releasing_is_not_kept(bool wrapperCollected)
    {
        // A decoded Kitty image of another size than its header is released at once, not at a drain. If the decoder
        // made it a wrapper around a shown SIXEL image's source, that source goes when the release completes.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.AllowNonSixelImages = true;
        parser.AllowNativeKittyGraphics = true;
        parser.Process(Image(1) + "\r\n");
        TerminalImage shown = Assert.Single(buffer.Images);
        SixelSource shared = shown.SixelSource!;
        RejectAWrapperAround(shared, parser, decoder!);
        Assert.NotNull(shared.Data);
        if (wrapperCollected)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));

        TerminalImage image = Assert.Single(buffer.Images, candidate => candidate.IsSixelImage);
        Assert.NotSame(shown.ImageHandle, image.ImageHandle);
        Assert.NotSame(shared, image.SixelSource);
        shared.Dispose(); // the release the wrapper started completes
        DisposeRetired(buffer);
        Assert.Single(buffer.ExportState(1000).Sixels!); // and it still exports once the release has completed
        buffer.ClearImages();
    }

    /// <summary>Kept out of the caller's frame, so that nothing there keeps the wrapper reachable.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RejectAWrapperAround(SixelSource shared, AnsiParser parser, ProbeDecoder decoder)
    {
        var rejected = new SourceWrapper(shared) { HoldRelease = true };
        decoder.KittyHandle = rejected;
        decoder.KittySizeOffset = 1;
        parser.Process("\x1b_Ga=T,i=7,f=24,s=1,v=1;AAAA\x1b\\");
        Assert.True(rejected.Disposed); // handed to its disposer, which has not finished
        decoder.KittyHandle = null;
        decoder.KittySizeOffset = 0;
    }

    [Fact]
    public void A_snapshot_whose_geometry_changes_while_the_decoder_is_asked_is_refused()
    {
        // Owners are kept for a snapshot of the destination's own geometry. If a host callback turns the snapshot into
        // a valid one of another size, the restore would resize the destination over the owner it kept.
        var budget = new NativeSixelBudget(maxPlacements: 2);
        (TerminalBuffer buffer, AnsiParser parser, ProbeDecoder? decoder) = NewTarget(budget, presenter: true);
        parser.Process(Image(1) + "\r\n");
        TerminalImage held = Assert.Single(buffer.Images);
        object owner = held.ImageHandle;
        TerminalStateSnapshot snapshot = SnapshotOf(1);
        TerminalStateSnapshot narrower = SnapshotOf(12, [1]);
        decoder!.DuringAccept = _ =>
        {
            foreach (System.Reflection.PropertyInfo property in typeof(TerminalStateSnapshot).GetProperties().Where(property => property.CanWrite))
                property.SetValue(snapshot, property.GetValue(narrower));
        };

        var refusal = Assert.Throws<InvalidOperationException>(() => TerminalStateTransfer.Restore(buffer, parser, snapshot));
        Assert.Contains("geometry", refusal.Message, StringComparison.Ordinal);

        Assert.Equal(12, snapshot.Cols); // the callback did change it
        Assert.Equal(20, buffer.Cols);
        Assert.Same(held, Assert.Single(buffer.Images));
        Assert.Same(owner, held.ImageHandle);
        Assert.NotNull(held.SixelSource!.Data);
        Assert.Equal(1, decoder.Calls);
        buffer.ClearImages();
    }

    [Fact]
    public void A_headless_destination_keeps_its_owner_too()
    {
        var budget = new NativeSixelBudget(maxPlacements: 1);
        (TerminalBuffer buffer, AnsiParser parser, _) = NewTarget(budget, presenter: false);
        parser.Process(Image(1) + "\r\n");
        object old = Assert.Single(buffer.Images).ImageHandle;

        TerminalStateTransfer.Restore(buffer, parser, SnapshotOf(1));

        Assert.Same(old, Assert.Single(buffer.Images).ImageHandle);
        Assert.Equal(1, budget.Usage.Placements);
        buffer.ClearImages();
    }

    private sealed class ProbeDecoder : IImageDecoder, INativeSixelDecoder
    {
        internal int Calls;
        internal bool Throw;
        internal Action? DuringDecode;
        internal object? KittyHandle;
        internal int KittyDecodes;
        internal bool AcceptExisting = true;
        internal Action<INativeSixelImage>? DuringAccept;
        internal bool FailDisposal;
        internal int KittySizeOffset;

        public bool AcceptsExistingNativeSixel(INativeSixelImage existing)
        {
            DuringAccept?.Invoke(existing);
            return AcceptExisting && existing is ProbeImage;
        }

        public INativeSixelImage? DecodeNativeSixel(SixelSource source, NativeSixelAllocation allocation)
        {
            if (Throw) throw new InvalidOperationException("unknown native resources");
            Calls++;
            DuringDecode?.Invoke();
            return new ProbeImage(source, allocation) { FailDisposal = FailDisposal };
        }

        public object? DecodeSixel(string data, out int width, out int height) { width = height = 0; return null; }
        public object? DecodeImageBytes(byte[] data, out int width, out int height) => DecodeSixel(string.Empty, out width, out height);
        public object? DecodeRawImage(byte[] data, int bpp, int width, int height, out int w, out int h)
        {
            w = width + KittySizeOffset;
            h = height;
            if (KittyHandle is not null) KittyDecodes++;
            return KittyHandle;
        }
    }

    /// <summary>A handle that wraps a source it does not own alone, and releases it when disposed.</summary>
    private sealed class SourceWrapper(SixelSource source) : IDeferredSixelImage, IDisposable
    {
        private bool _disposed;
        /// <summary>Dispose only starts the release; the test completes it on the source, as a host's own queue would.</summary>
        internal bool HoldRelease { get; init; }
        internal bool Disposed => _disposed;
        public bool IsMaterialized => false;
        public bool NeedsSource => true;
        public SixelSource Source => _disposed ? throw new ObjectDisposedException(nameof(SourceWrapper)) : source;
        public void Dispose()
        {
            _disposed = true;
            if (!HoldRelease) source.Dispose();
        }
    }

    /// <summary>A host decoder without the native contract: an import that needs a raster from it is refused.</summary>
    private sealed class UnboundedDecoder : IImageDecoder
    {
        public object? DecodeSixel(string data, out int width, out int height) { width = height = 0; return null; }
        public object? DecodeImageBytes(byte[] data, out int width, out int height) => DecodeSixel(string.Empty, out width, out height);
        public object? DecodeRawImage(byte[] data, int bpp, int width, int height, out int w, out int h) => DecodeSixel(string.Empty, out w, out h);
    }

    /// <summary>A renderer's owner: VT never disposes it, and its credit returns only when the host does.</summary>
    private sealed class ProbeImage(SixelSource source, NativeSixelAllocation allocation) : INativeSixelImage
    {
        internal bool Disposed;
        /// <summary>Disposal throws after it has made the owner unreadable, and before its credit is returned.</summary>
        internal bool FailDisposal;
        private bool _unreadable;
        public SixelSource Source => _unreadable ? throw new ObjectDisposedException(nameof(ProbeImage)) : source;
        public NativeSixelAllocation Allocation => allocation;
        public bool NeedsSource => true;
        public bool IsMaterialized => false;
        public NativeSixelDecodeState DecodeState => Disposed ? NativeSixelDecodeState.Disposed : NativeSixelDecodeState.Pending;

        public void Dispose()
        {
            if (FailDisposal)
            {
                _unreadable = true;
                throw new InvalidOperationException("the owner's disposal failed part-way");
            }

            Disposed = true;
            source.Dispose();
            allocation.Owner.CompleteDisposal(allocation);
        }
    }
}
