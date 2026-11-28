using System;
using Avalonia.Headless.XUnit;
using Ntilde.Rendering;
using Ntilde.Shell;
using Ntilde.VT;
using SkiaSharp;

namespace Ntilde.Tests.RenderTests;

public sealed class ControlledSnapshotTests
{
    private static readonly CellMetrics Metrics = new()
    {
        CellWidth = 8,
        CellHeight = 18,
        Baseline = 14,
        Ascent = 14,
        Descent = 4,
    };

    private static TerminalBuffer Buffer(string input)
    {
        var buffer = new TerminalBuffer(20, 3)
        {
            Theme = new TerminalTheme { Foreground = TermColor.White, Background = TermColor.Black },
        };
        new AnsiParser(buffer).Process(input);
        return buffer;
    }

    private static SKBitmap Capture(TerminalBuffer buffer, long? time, out SnapshotRenderContext context,
        bool preferredCursorBlink = true, GlyphCache? glyphCache = null,
        string typefaceFamily = BundledFontCatalog.DefaultTerminalFontFamily)
    {
        var bitmap = TerminalSnapshotRenderer.CaptureWithContext(buffer, Metrics, 168, 54,
            new TerminalSnapshotOptions
            {
                FontResolution = SnapshotFontResolution.LiveParity,
                TypefaceFamily = typefaceFamily,
                FillBackground = true,
                GlyphCache = glyphCache,
                RenderScaling = 2,
                PresentationTimeMs = time,
                PreferredCursorStyle = CursorStyle.Beam,
                PreferredCursorBlink = preferredCursorBlink,
            }, true, out var details);
        context = Assert.IsType<SnapshotRenderContext>(details.Context);
        Assert.Equal(context.Frame.Rows, details.Rows);
        Assert.Equal(context.Frame.Cols, details.Cols);
        return bitmap;
    }

    [AvaloniaTheory]
    [InlineData(0, true)]
    [InlineData(529, true)]
    [InlineData(530, false)]
    [InlineData(1059, false)]
    [InlineData(1060, true)]
    public void SyntheticClock_ControlsInk_AndReportsTheExactFrame(long time, bool visible)
    {
        var buffer = Buffer("\x1b[?25l \x1b[5;41mMMMM");
        using var picture = Capture(buffer, time, out var context);
        using var reference = Capture(Buffer(visible ? "\x1b[?25l \x1b[41mMMMM" : "\x1b[?25l \x1b[41m    "), null, out _);
        Assert.Equal(reference.Bytes, picture.Bytes);
        Assert.Equal(time, context.PresentationTimeMs);
        Assert.Equal(visible, context.TextBlinkVisible);
        Assert.False(context.Frame.CursorVisible);
        Assert.Equal(20, context.Frame.Cols);
        Assert.Equal(3, context.Frame.Rows);
        Assert.Equal(8, context.Frame.PixelGrid.OriginXPx);
        Assert.Equal(16, context.Frame.PixelGrid.CellWidthPx);
        Assert.Equal(36, context.Frame.PixelGrid.CellHeightPx);
        Assert.Equal(336, picture.Width);
        Assert.Equal(108, picture.Height);
    }

    [AvaloniaTheory]
    [InlineData(1, true, CursorStyle.Block)]
    [InlineData(2, false, CursorStyle.Block)]
    [InlineData(3, true, CursorStyle.Underline)]
    [InlineData(4, false, CursorStyle.Underline)]
    [InlineData(5, true, CursorStyle.Beam)]
    [InlineData(6, false, CursorStyle.Beam)]
    public void SyntheticClock_RespectsExplicitCursorBlinkAndShape(int mode, bool blinking, CursorStyle style)
    {
        var buffer = Buffer($"\x1b[{mode} q");
        using var on = Capture(buffer, 0, out var first, preferredCursorBlink: false);
        using var off = Capture(buffer, 530, out var second, preferredCursorBlink: false);
        Assert.True(first.Frame.CursorVisible);
        Assert.Equal(blinking, first.Frame.CursorBlinkEnabled);
        Assert.Equal(style, first.Frame.CursorStyle);
        Assert.Equal(!blinking, second.Frame.CursorVisible);
        if (blinking) Assert.NotEqual(on.Bytes, off.Bytes);
        else Assert.Equal(on.Bytes, off.Bytes);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultCursor_UsesThePresentingHostsBlinkPreference(bool blink)
    {
        using var bitmap = Capture(Buffer(""), 530, out var context, blink);
        Assert.Equal(blink, context.Frame.CursorBlinkEnabled);
        Assert.Equal(!blink, context.Frame.CursorVisible);
        Assert.Equal(CursorStyle.Beam, context.Frame.CursorStyle);
    }

    [AvaloniaFact]
    public void DefaultCapture_RemainsVisible_AndContextOwnsDetachedFontAndThemeFacts()
    {
        var buffer = Buffer("\x1b[?25l\x1b[5mMMMM");
        using var initial = Capture(buffer, null, out var context);
        using var fixedVisible = Capture(buffer, 0, out var other);
        Assert.Equal(initial.Bytes, fixedVisible.Bytes);
        Assert.Null(context.PresentationTimeMs);
        Assert.True(context.TextBlinkVisible);
        Assert.False(string.IsNullOrWhiteSpace(context.PrimaryFontFamily));
        Assert.Matches("^[a-f0-9]{64}$", context.PrimaryFontSha256!);
        Assert.Equal(context.PrimaryFontSha256, other.PrimaryFontSha256);
        Assert.Null(context.Frame.Theme.Source);
        Assert.Equal(256, context.Frame.Theme.AnsiPalette.Length);
        var palette = (TermColor[])context.Frame.Theme.AnsiPalette.Clone();
        new AnsiParser(buffer).Process("\x1b]4;1;rgb:12/34/56\a\x1b]11;rgb:11/22/33\a");
        Assert.Equal(TermColor.Black, context.Frame.Theme.Background);
        Assert.Equal(palette, context.Frame.Theme.AnsiPalette);
    }

    [AvaloniaFact]
    public void DrawGrid_IsReturnedWithoutRequestingFontOrThemeProvenance()
    {
        using var bitmap = TerminalSnapshotRenderer.CaptureWithContext(Buffer("plain"), Metrics, 168, 54,
            new TerminalSnapshotOptions { HideCursor = true }, false, out var capture);
        Assert.Equal(20, capture.Cols);
        Assert.Equal(3, capture.Rows);
        Assert.Equal(20, capture.BufferCols);
        Assert.Equal(3, capture.BufferRows);
        Assert.Null(capture.Context);
        Assert.Equal(168, bitmap.Width);
        Assert.Equal(54, bitmap.Height);
    }

    [AvaloniaFact]
    public void Simple_combining_clusters_draw_the_base_and_mark_at_their_own_columns()
    {
        using var cache = new GlyphCache();
        using var plain = Capture(Buffer("\x1b[?25lL ee R"), 0, out var context, glyphCache: cache);
        using var decomposed = Capture(Buffer("\x1b[?25lL e\u0301e\u0301 R"), 0, out _, glyphCache: cache);
        using var composed = Capture(Buffer("\x1b[?25lL \u00e9\u00e9 R"), 0, out _, glyphCache: cache);
        var grid = context.Frame.PixelGrid;
        int plainError = 0, composedError = 0;
        for (int y = 0; y < plain.Height; y++)
        {
            for (int x = 0; x < plain.Width; x++)
            {
                var background = plain.GetPixel(x, y);
                var actual = decomposed.GetPixel(x, y);
                if (y < grid.CellHeightPx && x >= grid.XForCol(2) && x < grid.XForCol(4))
                {
                    plainError += Math.Abs(actual.Red - background.Red);
                    composedError += Math.Abs(actual.Red - composed.GetPixel(x, y).Red);
                }
                else
                {
                    Assert.True(background == actual, $"Guard pixel ({x}, {y}) expected {background} and got {actual}.");
                }
            }
        }

        Assert.True(plainError > 0 && composedError < plainError,
            $"Expected the composed outline to agree more closely than plain e. Errors: {composedError}, {plainError}.");
        Assert.Empty(Assert.IsType<RenderedFallbackFrame>(context.Frame.Fallback).Runs);
    }

    [AvaloniaFact]
    public void Family_emoji_resolves_to_the_covering_macos_fallback_and_stays_in_two_cells()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Uses the Apple Color Emoji system font.");
        using var blank = Capture(Buffer("\x1b[?25l"), 0, out _);
        using var joined = Capture(Buffer("\x1b[?25l  👨‍👩‍👧"), 0, out var context);
        var faces = Assert.IsType<RenderedFallbackFrame>(context.Frame.Fallback);
        Assert.True(faces.Complete);
        var fallback = Assert.Single(faces.Runs);
        Assert.Equal((0, 2, 2, "Apple Color Emoji"), (fallback.Row, fallback.Column, fallback.Columns, fallback.Family));
        Assert.Matches("^[a-f0-9]{64}$", fallback.Tables["morx"]);
        int colored = 0;
        var grid = context.Frame.PixelGrid;
        for (int y = 0; y < joined.Height; y++)
        {
            for (int x = 0; x < joined.Width; x++)
            {
                var actual = joined.GetPixel(x, y);
                if (y < grid.CellHeightPx && x >= grid.XForCol(2) && x < grid.XForCol(4))
                {
                    if (actual.Red != actual.Green || actual.Green != actual.Blue)
                        colored++;
                }
                else
                {
                    Assert.Equal(blank.GetPixel(x, y), actual);
                }
            }
        }

        Assert.True(colored > 0);
    }

    [AvaloniaFact]
    public void Menlo_circle_ink_stays_in_its_narrow_cell_between_ascii_neighbors()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Uses the Menlo system font.");
        var metrics = new CellMetrics { CellWidth = 16, CellHeight = 30.5f, Baseline = 24.5f, Ascent = 24.5f, Descent = 6 };
        using var cache = new GlyphCache();
        var options = new TerminalSnapshotOptions
        {
            FontResolution = SnapshotFontResolution.LiveParity,
            TypefaceFamily = "Menlo",
            FontSize = 26,
            FillBackground = true,
            GlyphCache = cache,
            RenderScaling = 1,
            PresentationTimeMs = 0,
        };
        using var before = TerminalSnapshotRenderer.CaptureWithContext(
            Buffer("\x1b[?25l   L X"), metrics, 328, 93, options, true, out _);
        using var after = TerminalSnapshotRenderer.CaptureWithContext(
            Buffer("\x1b[?25l   L●X"), metrics, 328, 93, options, true, out var captured);
        var context = Assert.IsType<SnapshotRenderContext>(captured.Context);
        Assert.Equal("Menlo", context.PrimaryFontFamily);
        Assert.Empty(Assert.IsType<RenderedFallbackFrame>(context.Frame.Fallback).Runs);
        var grid = context.Frame.PixelGrid;
        int ink = 0;
        for (int y = 0; y < after.Height; y++)
        {
            for (int x = 0; x < after.Width; x++)
            {
                if (before.GetPixel(x, y) == after.GetPixel(x, y))
                    continue;
                Assert.True(y < grid.CellHeightPx && x >= grid.XForCol(4) && x < grid.XForCol(5),
                    $"Circle ink changed pixel ({x}, {y}) outside the assigned cell.");
                ink++;
            }
        }

        Assert.True(ink > 100, $"Expected a visible circle, measured {ink} changed pixels.");
    }

    [AvaloniaFact]
    public void Explicit_text_presentation_preserves_a_smiley_covered_by_the_primary_face()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Uses the Menlo system font.");
        const string prefix = "\x1b[?25lL ";
        using var blank = Capture(Buffer(prefix + "  R"), 0, out _, typefaceFamily: "Menlo");
        using var bare = Capture(Buffer(prefix + "\u263a R"), 0, out _, typefaceFamily: "Menlo");
        using var text = Capture(Buffer(prefix + "\u263a\ufe0e R"), 0, out var context, typefaceFamily: "Menlo");

        Assert.Equal("Menlo", context.PrimaryFontFamily);
        Assert.False(bare.Bytes.AsSpan().SequenceEqual(blank.Bytes));
        Assert.Empty(Assert.IsType<RenderedFallbackFrame>(context.Frame.Fallback).Runs);
        Assert.Equal(bare.Bytes, text.Bytes);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Explicit_text_presentation_and_adjacent_emoji_use_their_own_faces(bool textFirst)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Uses the Menlo and Apple Color Emoji system fonts.");
        const string prefix = "\x1b[?25lL ";
        const string smile = "\u263a";
        const string textSmile = smile + "\ufe0e";
        const string party = "🎉";
        string joined = textFirst ? textSmile + party : party + textSmile;
        string textOnly = textFirst ? smile + "  " : "  " + smile;
        string emojiOnly = textFirst ? " " + party : party + " ";
        using var actual = Capture(Buffer(prefix + joined + " R"), 0, out var context, typefaceFamily: "Menlo");
        using var text = Capture(Buffer(prefix + textOnly + " R"), 0, out _, typefaceFamily: "Menlo");
        using var emoji = Capture(Buffer(prefix + emojiOnly + " R"), 0, out _, typefaceFamily: "Menlo");

        var fallback = Assert.Single(Assert.IsType<RenderedFallbackFrame>(context.Frame.Fallback).Runs);
        Assert.Equal((0, textFirst ? 3 : 2, 2, "Apple Color Emoji"), (fallback.Row, fallback.Column, fallback.Columns, fallback.Family));
        var grid = context.Frame.PixelGrid;
        for (int y = 0; y < grid.CellHeightPx; y++)
        {
            for (int x = grid.XForCol(2); x < grid.XForCol(5); x++)
            {
                var textPixel = text.GetPixel(x, y);
                var emojiPixel = emoji.GetPixel(x, y);
                Assert.True(textPixel == SKColors.Black || emojiPixel == SKColors.Black, $"Isolated glyphs overlap at ({x}, {y}).");
                var expected = textPixel == SKColors.Black ? emojiPixel : textPixel;
                Assert.True(actual.GetPixel(x, y) == expected, $"Glyph pixel differs at ({x}, {y}).");
            }
        }
    }

    [AvaloniaFact]
    public void NegativeSyntheticTime_IsRefusedBeforeRendering()
        => Assert.Throws<ArgumentOutOfRangeException>(() => Capture(Buffer(""), -1, out _));
}
