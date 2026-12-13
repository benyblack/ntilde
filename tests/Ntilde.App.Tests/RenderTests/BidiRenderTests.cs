using Avalonia.Headless.XUnit;
using Ntilde.Rendering;
using Ntilde.Shell;
using Ntilde.VT;
using Xunit;

namespace Ntilde.Tests.RenderTests;

[Trait("Lane", "PlatformBoot")]
public class BidiRenderTests
{
    [AvaloniaFact]
    public void OpenCodeExplicitWidthsRenderLikeOrdinaryJoinedPersian()
    {
        var plain = new TerminalBuffer(20, 2);
        var explicitWidth = new TerminalBuffer(20, 2);
        new AnsiParser(plain).Process("\x1b[?1049hسلام");
        new AnsiParser(explicitWidth).Process("\x1b[?1049h\x1b]66;w=1;س\x1b\\\x1b]66;w=1;ل\x1b\\"
            + "\x1b]66;w=1;ا\x1b\\\x1b]66;w=1;م\x1b\\");

        var metrics = new CellMetrics { CellWidth = 12, CellHeight = 24, Baseline = 18, Ascent = 18, Descent = 6 };
        var options = new TerminalSnapshotOptions
        {
            EnableAutomaticBidi = true,
            FillBackground = true,
            HideCursor = true,
            TypefaceFamily = "Monospace",
            FontSize = 17,
        };
        using var expected = TerminalSnapshotRenderer.Capture(plain, metrics, 248, 56, options);
        using var actual = TerminalSnapshotRenderer.Capture(explicitWidth, metrics, 248, 56, options);
        Assert.Equal(expected.Bytes, actual.Bytes);
    }

    [AvaloniaFact]
    public void CursorAndSelectionFollowTheVisualColumnOfAnUnmarkedOpenCodeCell()
    {
        var buffer = new TerminalBuffer(20, 2);
        new AnsiParser(buffer).Process("\x1b[?1049hسلام");
        buffer.SetCursorPosition(0, 0);
        var metrics = new CellMetrics
        {
            CellWidth = 12,
            CellHeight = 24,
            Baseline = 18,
            Ascent = 18,
            Descent = 6,
        };
        var options = new TerminalSnapshotOptions
        {
            TypefaceFamily = "Monospace",
            FontSize = 17,
            FillBackground = true,
            HideCursor = true,
            PreferredCursorBlink = false,
            PreferredCursorStyle = CursorStyle.Block,
            EnableAutomaticBidi = true,
        };
        using var baseline = TerminalSnapshotRenderer.Capture(buffer, metrics, 248, 56, options);
        using var cursor = TerminalSnapshotRenderer.Capture(buffer, metrics, 248, 56, options with { HideCursor = false });
        var selection = new SelectionState { IsActive = true, Start = (0, 0), End = (0, 0) };
        using var selected = TerminalSnapshotRenderer.Capture(buffer, metrics, 248, 56, options with { Selection = selection });

        const int rowTop = 5;
        const int firstCell = 10;
        const int fourthCell = 46;
        Assert.Equal(baseline.GetPixel(firstCell, rowTop), cursor.GetPixel(firstCell, rowTop));
        Assert.Equal(baseline.GetPixel(firstCell, rowTop), selected.GetPixel(firstCell, rowTop));
        Assert.NotEqual(baseline.GetPixel(fourthCell, rowTop), cursor.GetPixel(fourthCell, rowTop));
        Assert.NotEqual(baseline.GetPixel(fourthCell, rowTop), selected.GetPixel(fourthCell, rowTop));
    }
}
