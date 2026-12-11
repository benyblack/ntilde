using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using SkiaSharp;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Ntilde.Shell;
using Ntilde.VT;

namespace Ntilde.Tests.Core;

public sealed class TerminalViewCursorBlinkTests
{
    [AvaloniaTheory]
    [InlineData(1, "\u001b[!p")]
    [InlineData(3, "\u001b[!p")]
    [InlineData(5, "\u001b[!p")]
    [InlineData(1, "\u001bc")]
    [InlineData(3, "\u001bc")]
    [InlineData(5, "\u001bc")]
    public void Application_blink_starts_ticks_and_resets_until_the_host_default_is_restored(int style, string reset)
    {
        using var fixture = new ViewFixture(hostBlink: false);
        fixture.AssertBlinkTimer(false);
        fixture.Process($"\u001b[{style} q"); // mode change alone, without printable output
        fixture.AssertBlinkTimer(true);
        fixture.TickBlink();
        Assert.False(fixture.BlinkPhase);
        fixture.TickRender(); // a blink-driven frame must not restart the timer
        Assert.False(fixture.BlinkPhase);
        fixture.ResetBlink();
        Assert.True(fixture.BlinkPhase);
        fixture.AssertBlinkTimer(true);
        fixture.TickBlink();
        fixture.Process("\u001b[2;3H"); // VT cursor movement also resets the effective blink
        Assert.True(fixture.BlinkPhase);
        fixture.Process(reset);
        fixture.AssertBlinkTimer(false);
        Assert.True(fixture.BlinkPhase);
    }

    [AvaloniaTheory]
    [InlineData(false, 5, true)]
    [InlineData(true, 6, false)]
    public void Host_setting_changes_preserve_explicit_application_cursor_choices(bool hostBlink, int style, bool expectedBlink)
    {
        using var fixture = new ViewFixture(hostBlink);
        fixture.Process($"\u001b[{style} q");
        fixture.AssertBlinkTimer(expectedBlink);
        foreach (bool setting in new[] { !hostBlink, hostBlink })
        {
            fixture.View.ApplySettings(new TerminalSettings { CursorBlink = setting, CursorStyle = "Block" });
            fixture.AssertBlinkTimer(expectedBlink);
            Assert.False(fixture.Buffer.Modes.CursorStyleIsDefault);
            Assert.Equal(CursorStyle.Beam, fixture.Buffer.Modes.CursorStyle);
        }
        fixture.Process("\u001b[!p");
        fixture.AssertBlinkTimer(hostBlink);
    }

    [AvaloniaFact]
    public void Application_blink_stays_gated_by_focus_visibility_attachment_and_retirement()
    {
        using var fixture = new ViewFixture(hostBlink: false);
        fixture.Process("\u001b[5 q");
        fixture.AssertBlinkTimer(true);
        Assert.True(fixture.Other.Focus());
        fixture.AssertBlinkTimer(false);
        fixture.TickBlink(); // a previously queued tick cannot restart blinking
        Assert.True(fixture.BlinkPhase);
        Assert.True(fixture.View.Focus());
        fixture.AssertBlinkTimer(true);
        fixture.View.IsVisible = false;
        fixture.View.ApplySettings(new TerminalSettings { CursorBlink = false });
        fixture.AssertBlinkTimer(false);
        fixture.View.IsVisible = true;
        Assert.True(fixture.View.Focus());
        fixture.AssertBlinkTimer(true);
        fixture.Window.Content = null;
        fixture.TickBlink();
        Assert.Empty(fixture.View.RunningTimersForTest);
        fixture.Window.Content = fixture.Panel;
        Dispatcher.UIThread.RunJobs();
        Assert.True(fixture.View.Focus());
        fixture.AssertBlinkTimer(true);
        fixture.View.Retire();
        fixture.Process("\u001b[1 q");
        fixture.ResetBlink();
        fixture.TickBlink();
        Assert.Empty(fixture.View.RunningTimersForTest);
    }

    [AvaloniaFact]
    public void Replacing_the_buffer_refreshes_its_application_blink_override()
    {
        using var fixture = new ViewFixture(hostBlink: false);
        var buffer = new TerminalBuffer(80, 24);
        var parser = new AnsiParser(buffer);
        parser.Process("\u001b[5 q");
        fixture.View.SetBuffer(buffer);
        fixture.AssertBlinkTimer(true);
        var steady = new TerminalBuffer(80, 24);
        new AnsiParser(steady).Process("\u001b[6 q");
        fixture.View.SetBuffer(steady);
        fixture.AssertBlinkTimer(false);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_hidden_VT_cursor_never_blinks_and_showing_it_refreshes_the_override(bool hostBlink)
    {
        using var fixture = new ViewFixture(hostBlink);
        fixture.Process("\u001b[5 q");
        fixture.AssertBlinkTimer(true);
        fixture.Process("\u001b[?25l");
        fixture.AssertBlinkTimer(false);
        Assert.True(fixture.BlinkPhase);
        fixture.TickBlink();
        fixture.AssertBlinkTimer(false);
        fixture.View.ApplySettings(new TerminalSettings { CursorBlink = !hostBlink });
        fixture.AssertBlinkTimer(false);
        fixture.Process("\u001b[?25h");
        fixture.AssertBlinkTimer(true);
        fixture.Process("\u001b[?25l\u001b[6 q\u001b[?25h");
        fixture.AssertBlinkTimer(false);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Input_clears_transient_suppression_and_redraws_a_steady_cursor(bool hostBlink)
    {
        using var fixture = new ViewFixture(hostBlink);
        fixture.Process("\u001b[6 q");
        fixture.Buffer.EnterBatchWrite();
        try { fixture.Buffer.ExtendCursorSuppression_NoLock(TimeSpan.FromDays(1)); }
        finally { fixture.Buffer.ExitBatchWrite(); }
        Assert.NotEqual(0, fixture.SuppressedUntil);
        Assert.False(fixture.Dirty);
        fixture.ResetBlink();
        Assert.Equal(0, fixture.SuppressedUntil);
        Assert.True(fixture.Dirty);
        fixture.AssertBlinkTimer(false);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_frame_that_hides_the_cursor_for_the_parsers_hold_notes_when_the_hold_ends(bool hostBlink)
    {
        // Output that hides and shows the cursor in one chunk holds it back for a moment. Nothing in the buffer
        // changes when that is over, so the view has to ask for the frame that draws the cursor again itself: a
        // steady cursor has no blink to bring it back.
        using var fixture = new ViewFixture(hostBlink);
        fixture.Process("\u001b[2 q");
        fixture.RenderLiveFrame();
        Assert.Equal(0, fixture.CursorHeldUntil);

        fixture.HoldCursor();
        long until = fixture.SuppressedUntil;
        Assert.NotEqual(0, until);
        Assert.Equal(0, fixture.CursorHeldUntil); // asking for a frame notes nothing: the frame does, when it hides the cursor
        fixture.TickRender();
        fixture.RenderLiveFrame();
        Assert.Equal(until, fixture.CursorHeldUntil);

        // Not before the hold is over, and once when it is.
        Assert.False(fixture.View.TakeCursorHoldExpiry(until - 1));
        Assert.Equal(until, fixture.CursorHeldUntil);
        Assert.True(fixture.View.TakeCursorHoldExpiry(until));
        Assert.False(fixture.View.TakeCursorHoldExpiry(until + 1));
        Assert.Equal(0, fixture.CursorHeldUntil);

        // A frame drawn once the hold is gone draws the cursor and leaves nothing to wait for.
        fixture.HoldCursor();
        fixture.RenderLiveFrame();
        Assert.NotEqual(0, fixture.CursorHeldUntil);
        fixture.Buffer.ClearCursorSuppression();
        fixture.RenderLiveFrame();
        Assert.Equal(0, fixture.CursorHeldUntil);
    }

    [AvaloniaFact]
    public void A_frame_that_would_draw_no_cursor_anyway_notes_no_hold()
    {
        // A frame after the hold would be the same picture again: a full render for nothing.
        using var fixture = new ViewFixture(hostBlink: false);
        fixture.Process("\u001b[2 q");
        fixture.HoldCursor();
        fixture.RenderLiveFrame();
        Assert.NotEqual(0, fixture.CursorHeldUntil);

        // The program has hidden the cursor.
        fixture.Process("\u001b[?25l");
        fixture.HoldCursor();
        fixture.RenderLiveFrame();
        Assert.Equal(0, fixture.CursorHeldUntil);
        fixture.Process("\u001b[?25h");
        fixture.HoldCursor();
        fixture.RenderLiveFrame();
        Assert.NotEqual(0, fixture.CursorHeldUntil);

        // The pane does not have the focus.
        Assert.True(fixture.Other.Focus());
        fixture.RenderLiveFrame();
        Assert.Equal(0, fixture.CursorHeldUntil);
        Assert.True(fixture.View.Focus());
        fixture.HoldCursor(); // taking the focus is input, which ends a hold
        fixture.RenderLiveFrame();
        Assert.NotEqual(0, fixture.CursorHeldUntil);

        // The view is scrolled into history, where no cursor is painted.
        fixture.Process(string.Concat(Enumerable.Repeat("line\r\n", 60)));
        fixture.HoldCursor();
        fixture.RenderLiveFrame();
        Assert.NotEqual(0, fixture.CursorHeldUntil);
        fixture.View.ScrollOffset = 5;
        Assert.Equal(5, fixture.View.ScrollOffset);
        fixture.RenderLiveFrame();
        Assert.Equal(0, fixture.CursorHeldUntil);
        fixture.View.ScrollOffset = 0;
        fixture.RenderLiveFrame();
        Assert.NotEqual(0, fixture.CursorHeldUntil);

        // A blinking cursor in the dark half of its blink.
        fixture.Process("\u001b[1 q");
        fixture.HoldCursor();
        fixture.TickBlink();
        Assert.False(fixture.BlinkPhase);
        fixture.RenderLiveFrame();
        Assert.Equal(0, fixture.CursorHeldUntil);
    }

    [AvaloniaFact]
    public void A_screenshot_taken_while_the_cursor_is_held_is_not_a_frame_to_follow_up()
    {
        using var fixture = new ViewFixture(hostBlink: false);
        fixture.Process("\u001b[2 q");
        fixture.RenderLiveFrame();
        fixture.HoldCursor();
        _ = fixture.CursorIsRendered(); // an offscreen pass of the view, which hides the cursor too
        Assert.Equal(0, fixture.CursorHeldUntil);
    }

    [AvaloniaFact]
    public void The_render_tick_asks_for_the_frame_that_shows_a_held_cursor_again()
    {
        using var fixture = new ViewFixture(hostBlink: false);
        fixture.Process("\u001b[2 q");
        fixture.HoldCursor();
        fixture.TickRender();
        fixture.RenderLiveFrame();
        long until = fixture.SuppressedUntil;
        Assert.Equal(until, fixture.CursorHeldUntil);
        Assert.False(fixture.Dirty);

        // A tick while the hold lasts asks for nothing.
        long frames = fixture.FramesAskedFor;
        fixture.TickRender();
        Assert.Equal(frames, fixture.FramesAskedFor);

        // The hold the last frame hid the cursor for is over: the tick takes it and asks for a frame.
        fixture.CursorHeldUntil = 1;
        fixture.TickRender();
        Assert.Equal(frames + 1, fixture.FramesAskedFor);
        Assert.Equal(0, fixture.CursorHeldUntil);
        Assert.False(fixture.Dirty);

        // Once for a hold: the next tick has nothing to take.
        fixture.TickRender();
        Assert.Equal(frames + 1, fixture.FramesAskedFor);
    }

    [AvaloniaFact]
    public void A_hold_that_runs_out_during_synchronized_output_waits_for_the_update_to_end()
    {
        // A frame in the middle of a synchronized update would show output the program has not finished. The frame
        // that ends the update draws the cursor; until then the hold that ran out stays where it is.
        using var fixture = new ViewFixture(hostBlink: false);
        fixture.Process("\u001b[2 q");
        fixture.HoldCursor();
        fixture.TickRender();
        fixture.RenderLiveFrame();
        fixture.CursorHeldUntil = 1; // over, as far as the clock goes

        // Synchronized output ends by itself after 200 ms on the wall clock, and the tick is what ends it. A tick
        // that found the update still open afterwards did not do that, so only such a tick is looked at: a test
        // thread held up between the two lines below just begins the update again.
        long frames;
        int attempts = 0;
        do
        {
            Assert.True(++attempts <= 20, "the update was never still open after the tick");
            fixture.Buffer.EndSync();
            fixture.TickRender(); // the frame the end of an update asks for, out of the way
            fixture.CursorHeldUntil = 1;
            fixture.Buffer.BeginSync();
            frames = fixture.FramesAskedFor;
            fixture.TickRender();
        }
        while (!fixture.Buffer.IsSynchronizedOutput);
        Assert.Equal(frames, fixture.FramesAskedFor);
        Assert.Equal(1, fixture.CursorHeldUntil);

        fixture.Buffer.EndSync(); // asks for the frame of the finished update itself
        fixture.TickRender();
        Assert.Equal(frames + 1, fixture.FramesAskedFor);
    }

    [AvaloniaTheory]
    [Trait("Lane", "PlatformBoot")]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void Application_blink_controls_the_rendered_cursor_when_the_host_default_is_steady(int style)
    {
        using var fixture = new ViewFixture(hostBlink: false);
        fixture.View.ApplySettings(new TerminalSettings
        {
            CursorBlink = false,
            WindowOpacity = 1,
            FontFamily = "Cascadia Code, Consolas, Monospace"
        });
        fixture.Buffer.Theme.CursorColor = TermColor.FromRgb(255, 0, 0);
        fixture.Process($"\u001b[{style} q");
        fixture.TickBlink();
        Assert.False(fixture.CursorIsRendered());
        fixture.ResetBlink();
        Assert.True(fixture.CursorIsRendered());
    }

    private sealed class ViewFixture : IDisposable
    {
        public TerminalBuffer Buffer { get; } = new(80, 24);
        public TerminalView View { get; } = new() { Height = 300 };
        public Button Other { get; } = new() { Content = "Other focus" };
        public DockPanel Panel { get; } = new();
        public Window Window { get; }
        private readonly AnsiParser _parser;

        public ViewFixture(bool hostBlink)
        {
            _parser = new AnsiParser(Buffer);
            View.SetBuffer(Buffer);
            View.ApplySettings(new TerminalSettings { CursorBlink = hostBlink });
            DockPanel.SetDock(Other, Dock.Bottom);
            Panel.Children.Add(Other);
            Panel.Children.Add(View);
            Window = new Window { Content = Panel, Width = 800, Height = 400 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.True(View.Focus());
            Assert.True(View.IsKeyboardFocusWithin);
            TickRender();
        }

        public long SuppressedUntil
        {
            get
            {
                Buffer.Lock.EnterReadLock();
                try { return Buffer.CursorSuppressedUntilUtcTicks; }
                finally { Buffer.Lock.ExitReadLock(); }
            }
        }
        public bool Dirty => (bool)typeof(TerminalView).GetField("_isDirty", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(View)!;
        public long FramesAskedFor => View.FramesAskedForByRenderTickForTest;

        /// <summary>Holds the cursor back as the parser does after a hide and a show in one chunk, but for a day, so that no test outlives it.</summary>
        public void HoldCursor()
        {
            Buffer.EnterBatchWrite();
            try { Buffer.ExtendCursorSuppression_NoLock(TimeSpan.FromDays(1)); }
            finally { Buffer.ExitBatchWrite(); }
            Buffer.Invalidate(); // the parser invalidates after it extends the hold
        }
        public long CursorHeldUntil
        {
            get => (long)HeldUntilField.GetValue(View)!;
            set => HeldUntilField.SetValue(View, value);
        }
        private static FieldInfo HeldUntilField =>
            typeof(TerminalView).GetField("_cursorHeldUntilUtcTicks", BindingFlags.Instance | BindingFlags.NonPublic)!;
        public bool CursorIsRendered()
        {
            using var target = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(View.Bounds.Width), (int)Math.Ceiling(View.Bounds.Height)), new Vector(96, 96));
            View.RenderOffscreen(target);
            using var stream = new MemoryStream();
            target.Save(stream, PngBitmapEncoderOptions.Default);
            using var bitmap = SKBitmap.Decode(stream.ToArray());
            for (int y = 0; y < bitmap.Height; y++)
                for (int x = 0; x < bitmap.Width; x++)
                {
                    SKColor pixel = bitmap.GetPixel(x, y);
                    if (pixel.Red > 200 && pixel.Green < 50 && pixel.Blue < 50) return true;
                }
            return false;
        }
        /// <summary>Draws a frame of the window as the compositor would, which calls the view's Render.</summary>
        public void RenderLiveFrame()
        {
            View.InvalidateVisual();
            Dispatcher.UIThread.RunJobs();
            using var frame = Window.CaptureRenderedFrame();
            Assert.NotNull(frame);
        }
        public bool BlinkPhase => (bool)typeof(TerminalView).GetField("_cursorBlinkPhase", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(View)!;
        public void AssertBlinkTimer(bool expected) => Assert.Equal(expected, View.RunningTimersForTest.Contains("cursor blink"));
        public void Process(string text) { _parser.Process(text); TickRender(); }
        public void TickRender() => Invoke("OnRenderTimerTick", null, EventArgs.Empty);
        public void TickBlink() => Invoke("OnCursorBlinkTick", null, EventArgs.Empty);
        public void ResetBlink() => Invoke("ResetCursorBlink");
        private void Invoke(string method, params object?[] args) =>
            typeof(TerminalView).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(View, args);
        public void Dispose() { View.Retire(); Window.Close(); Dispatcher.UIThread.RunJobs(); }
    }
}
