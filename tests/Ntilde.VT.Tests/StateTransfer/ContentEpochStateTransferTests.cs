using System;
using System.Linq;
using Ntilde.VT;
using Xunit;

namespace Ntilde.VT.Tests.StateTransfer;

/// <summary>
/// A wholesale import changes <see cref="TerminalBuffer.ContentEpoch"/>, which a selection is checked against: a selection
/// made on rows an import replaced neither reads nor draws.
/// </summary>
public class ContentEpochStateTransferTests
{
    private static (AnsiParser Parser, TerminalBuffer Buffer) NewPair(int cols = 80, int rows = 24, int maxHistory = 10_000)
    {
        var buffer = new TerminalBuffer(cols, rows) { MaxHistory = maxHistory };
        var parser = new AnsiParser(buffer, forceConPtyFiltering: false) { ImageDecoder = null };
        return (parser, buffer);
    }

    private static TerminalStateSnapshot SnapshotOf(TerminalBuffer buffer, AnsiParser parser, int maxScrollbackRows = int.MaxValue)
    {
        TerminalStateSnapshot snapshot = buffer.ExportState(maxScrollbackRows);
        snapshot.Parser = parser.ExportState();
        return snapshot;
    }

    private static string Lines(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"line {i:D4}\r\n"));

    /// <summary>As the view copies: the epoch is compared, and the rows read, under one hold of the read lock.</summary>
    private static string SelectedText(SelectionState selection, TerminalBuffer buffer)
    {
        buffer.Lock.EnterReadLock();
        try { return selection.GetSelectedText(buffer); }
        finally { buffer.Lock.ExitReadLock(); }
    }

    [Fact]
    public void An_import_changes_the_content_epoch_and_ordinary_output_does_not()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Lines(30));
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        long before = target.ContentEpoch;

        targetParser.Process(Lines(30));
        target.Resize(100, 30);
        Assert.Equal(before, target.ContentEpoch);

        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));
        Assert.NotEqual(before, target.ContentEpoch);
    }

    [Fact]
    public void A_restore_that_reflows_the_buffer_first_changes_the_epoch_before_the_rows_can_be_read()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair(cols: 100, rows: 30);
        parser.Process(Lines(40));
        (AnsiParser targetParser, TerminalBuffer target) = NewPair(cols: 80, rows: 24);
        targetParser.Process(Lines(40));
        long before = target.ContentEpoch;

        // The resize that makes the geometry the snapshot's reflows the rows, then signals; the import comes after. A copy
        // that runs in between must already find a selection made on the old rows out of date.
        long? atTheResize = null;
        target.OnInvalidate += () => atTheResize ??= target.ContentEpoch;

        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        Assert.NotNull(atTheResize);
        Assert.NotEqual(before, atTheResize);
    }

    [Fact]
    public void A_selection_made_before_an_import_reads_nothing_from_the_rows_that_replaced_its_own()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process("what the daemon holds\r\n");
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        targetParser.Process("what was selected\r\n");

        var selection = new SelectionState { Start = (0, 0), End = (0, 16), IsActive = true, ContentEpoch = target.ContentEpoch };
        Assert.Equal("what was selected", SelectedText(selection, target));

        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        // The same coordinates now hold the daemon's text; the selection was not made on it.
        Assert.False(selection.IsCurrentFor(target));
        Assert.Equal(string.Empty, SelectedText(selection, target));

        var fresh = new SelectionState { Start = (0, 0), End = (0, 20), IsActive = true, ContentEpoch = target.ContentEpoch };
        Assert.Equal("what the daemon holds", SelectedText(fresh, target));
    }

    [Fact]
    public void A_selection_is_drawn_only_on_the_rows_it_was_made_on()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process("what the daemon holds\r\n");
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        targetParser.Process("what was selected\r\n");
        var made = new SelectionState { Start = (0, 0), End = (0, 16), IsActive = true, ContentEpoch = target.ContentEpoch };

        RenderSnapshotRequest Request(SelectionState selection) => new()
        {
            ViewportRows = target.Rows,
            ViewportCols = target.Cols,
            Selection = selection,
            SelectionRelativeToViewport = true,
        };

        using (var drawn = target.CaptureRenderSnapshot(Request(made), out _)) Assert.True(drawn.SelectionRows.Length > 0);

        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        // The restored rows are not the ones it named: not drawn. One made on the restored rows is.
        using (var stale = target.CaptureRenderSnapshot(Request(made), out _)) Assert.Equal(0, stale.SelectionRows.Length);
        var fresh = new SelectionState { Start = (0, 0), End = (0, 16), IsActive = true, ContentEpoch = target.ContentEpoch };
        using (var current = target.CaptureRenderSnapshot(Request(fresh), out _)) Assert.True(current.SelectionRows.Length > 0);
    }

    [Fact]
    public void A_selection_copy_keeps_its_epoch_and_does_not_follow_the_original()
    {
        var selection = new SelectionState { Start = (0, 1), End = (2, 3), IsActive = true, ContentEpoch = 4 };

        SelectionState copy = selection.Copy();
        selection.Clear();

        Assert.True(copy.IsActive);
        Assert.Equal(((0, 1), (2, 3), (long?)4), (copy.Start, copy.End, copy.ContentEpoch));
    }
}
