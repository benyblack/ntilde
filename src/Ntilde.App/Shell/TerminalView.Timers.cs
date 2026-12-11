using Ntilde.VT;
using Ntilde.Rendering;

namespace Ntilde.Shell
{
    /// <summary>
    /// The render loop and the view's other timers: what each tick does, when they run, and stopping them for
    /// good when the pane is disposed.
    /// </summary>
    public partial class TerminalView
    {
        // The end, in UTC ticks, of the hold that hid the cursor in the frame last drawn, or 0 when that frame drew
        // it. Render sets it, where it decides to hide the cursor. UI thread only.
        private long _cursorHeldUntilUtcTicks;

        /// <summary>
        /// Whether the hold that hid the cursor in the last frame has run out, so that the cursor needs a frame to
        /// come back in. True once for a hold.
        /// </summary>
        /// <remarks>
        /// The parser holds the cursor back for a moment after output that hid and showed it in one chunk, so that
        /// a program repainting in a loop does not make it flicker (<c>TerminalBuffer.CursorSuppressedUntilUtcTicks</c>).
        /// Nothing in the buffer changes when that moment is over, so nothing asked for a frame: a blinking cursor
        /// came back with its next blink, and a steady one stayed hidden until the program wrote again or a key
        /// was pressed.
        /// </remarks>
        internal bool TakeCursorHoldExpiry(long nowUtcTicks)
        {
            if (_cursorHeldUntilUtcTicks == 0 || nowUtcTicks < _cursorHeldUntilUtcTicks) return false;
            _cursorHeldUntilUtcTicks = 0;
            return true;
        }

        private void OnRenderTimerTick(object? sender, EventArgs e)
        {
            // SGR text blink uses this existing tick, independently of cursor focus/mode.
            // No reported ink means no animation invalidations or additional timers.
            if (ShouldRunUiTimers() && _buffer?.IsSynchronizedOutput != true && _textBlink.Advance()) _isDirty = true;
            if (!_isDirty && _buffer?.IsSynchronizedOutput == true)
            {
                _buffer.FlushSynchronizedOutputTimeout();
            }

            if (_showRenderHud)
            {
                long now = DateTime.UtcNow.Ticks;
                if (TimeSpan.FromTicks(now - _lastHudUpdateTicks).TotalMilliseconds >= 100)
                {
                    _lastHudUpdateTicks = now;
                    _isDirty = true;
                }
            }

            // A hold that hid the cursor in the last frame and has run out needs a frame of its own, if nothing else
            // is asking for one. After the lines above, so that a frame asked for here does not stand in the way of
            // the synchronized-output timeout.
            long cursorHeldUntil = _cursorHeldUntilUtcTicks;
            bool onlyForTheCursor = !_isDirty && TakeCursorHoldExpiry(DateTime.UtcNow.Ticks);
            if (onlyForTheCursor) _isDirty = true;

            if (_isDirty)
            {
                if (!_isUiRenderable)
                {
                    RendererStatistics.RecordHiddenInvalidationRequest();
                    return;
                }

                if (_buffer != null)
                {
                    int cursorRow, cursorCol;
                    long cursorSuppressedUntil;
                    bool blinkEnabled, synchronizedOutput;
                    _buffer.Lock.EnterReadLock();
                    try
                    {
                        cursorRow = _buffer.InternalCursorRow;
                        cursorCol = _buffer.InternalCursorCol;
                        cursorSuppressedUntil = _buffer.CursorSuppressedUntilUtcTicks;
                        blinkEnabled = ResolveCursorBlinkEnabled(_buffer.Modes);
                        synchronizedOutput = _buffer.IsSynchronizedOutput;
                    }
                    finally { _buffer.Lock.ExitReadLock(); }

                    // Not during synchronized output: a frame now would show an update the program has not finished.
                    // Looked at here, under the lock the parser begins such an update under, and not earlier in the
                    // tick. The hold stays as it was; the frame that ends the update, or its timeout, draws the cursor.
                    if (onlyForTheCursor && synchronizedOutput)
                    {
                        _cursorHeldUntilUtcTicks = cursorHeldUntil;
                        _isDirty = false;
                        return;
                    }

                    RefreshCursorBlinkTimerState(blinkEnabled);

                    if (cursorRow != _lastCursorRow || cursorCol != _lastCursorCol)
                    {
                        _lastCursorRow = cursorRow;
                        _lastCursorCol = cursorCol;
                        CommandAssistAnchorHintChanged?.Invoke();

                        // Reset blink timer on VT cursor movement (like in Vim)
                        // Ensure we don't override the transient cursor suppression (used by AnsiParser for animated text)
                        long now = DateTime.UtcNow.Ticks;
                        if (blinkEnabled && _cursorBlinkTimer.IsEnabled && cursorSuppressedUntil <= now)
                        {
                            TerminalLogger.Debug($"[TerminalView] OnRenderTimerTick: VT cursor moved ({_lastCursorRow},{_lastCursorCol}). Resetting blink phase.");
                            _cursorBlinkPhase = true;
                            _cursorBlinkTimer.Stop();
                            _cursorBlinkTimer.Start();
                        }
                        else if (cursorSuppressedUntil > now)
                        {
                            TerminalLogger.Debug($"[TerminalView] OnRenderTimerTick: VT cursor moved, but suppressed until {cursorSuppressedUntil} (now {now})");
                        }
                    }
                }

                _isDirty = false;
                FramesAskedForByRenderTickForTest++;
                InvalidateVisual();
            }
        }

        /// <summary>How many frames the render tick has asked for.</summary>
        internal long FramesAskedForByRenderTickForTest { get; private set; }

        private void OnCursorBlinkTick(object? sender, EventArgs e)
        {
            if (!ShouldRunCursorBlinkTimer())
            {
                RefreshCursorBlinkTimerState();
                return;
            }

            _cursorBlinkPhase = !_cursorBlinkPhase;
            _isDirty = true;
        }

        private void ResetCursorBlink()
        {
            if (!ShouldRunUiTimers()) return;

            // Input makes a steady cursor visible too; only restarting the timer depends on blink.
            // Block transient cursor suppression for 200ms to allow smooth TUI navigation
            _buffer?.BlockCursorSuppression(TimeSpan.FromMilliseconds(200));

            _cursorBlinkPhase = true;
            _cursorBlinkTimer.Stop();
            // Restart only if blink should be running at all: an unconditional Start here
            // would resurrect the timer on an unfocused pane and undo the #126 gating.
            if (ShouldRunCursorBlinkTimer())
            {
                _cursorBlinkTimer.Start();
            }
            _isDirty = true;
            InvalidateVisual();
        }

        private void OnMetricsTimerTick(object? sender, EventArgs e)
        {
            if (_buffer == null) return;

            var m = _buffer.GetMemoryMetrics(_renderCaches.Glyphs.EntryCount, _renderCaches.Glyphs.AllocatedAtlasBytes);

            // Format for easy log parsing/grep
            TerminalLogger.Debug(
                $"[TerminalMemory] " +
                $"ScrollbackMB={m.ScrollbackBytes / 1024.0 / 1024.0:F2} | " +
                $"Pages={m.ActivePages} (pooled={m.PooledPages}) | " +
                $"ViewportCells={m.ViewportCells} | " +
                $"GlyphCache={m.GlyphCacheEntries} entries ({m.GlyphCacheAtlasBytes / 1024.0 / 1024.0:F1} MB atlas)"
            );
        }

        /// <summary>The names of this view's timers that are running now.</summary>
        internal IReadOnlyList<string> RunningTimersForTest
        {
            get
            {
                var running = new List<string>();
                if (_renderTimer.IsEnabled) running.Add("render");
                if (_cursorBlinkTimer.IsEnabled) running.Add("cursor blink");
                if (_scrollAnimationTimer.IsEnabled) running.Add("scroll animation");
                if (_metricsTimer.IsEnabled) running.Add("metrics");
                if (IsBellFlashActive) running.Add("visual flash");
                if (_autoScrollTimer?.IsEnabled == true) running.Add("auto-scroll");
                if (_resizeThrottleTimer?.IsEnabled == true) running.Add("resize throttle");
                return running;
            }
        }

        private void StartUiTimers()
        {
            if (_uiTimersRunning) return;
            _textBlink.Restart();
            _renderTimer.Start();
            // Blink is gated separately from the render timer: output still arrives on an
            // unfocused pane and must render, but its cursor is not drawn at all.
            RefreshCursorBlinkTimerState();
            _uiTimersRunning = true;
            RendererStatistics.RecordTerminalViewTimersStarted();
        }

        /// The blink timer only earns its keep while the cursor is actually drawn.
        ///
        /// Render() already does `bool hideCursor = !IsKeyboardFocusWithin;`, so on an
        /// unfocused pane every blink tick set _isDirty, the render timer turned that into
        /// an InvalidateVisual, and the resulting frame was pixel-identical - a full render
        /// pass every 530 ms per unfocused pane, forever, for nothing (#126). With several
        /// panes open that is the dominant source of idle wakeups.
        ///
        /// Deliberately not folded into ShouldRunUiTimers(): that gates the render timer
        /// too, and stopping *that* on focus loss would freeze output from a background
        /// shell - a correctness bug, not a saving.
        internal bool PreferredCursorBlink => _cursorBlinkEnabled;

        private bool ResolveCursorBlinkEnabled(ModeState modes) =>
            modes.IsCursorVisible && (modes.CursorStyleIsDefault ? _cursorBlinkEnabled : modes.IsCursorBlinkEnabled);

        private bool GetEffectiveCursorBlinkEnabled()
        {
            var buffer = _buffer;
            if (buffer is null) return _cursorBlinkEnabled;
            buffer.Lock.EnterReadLock();
            try { return ResolveCursorBlinkEnabled(buffer.Modes); }
            finally { buffer.Lock.ExitReadLock(); }
        }

        private bool ShouldRunCursorBlinkTimer() =>
            ShouldRunUiTimers() && ShouldRunCursorBlinkTimer(GetEffectiveCursorBlinkEnabled(), IsKeyboardFocusWithin);

        /// The rule itself, as a pure function so it can be tested without a visual tree or
        /// a focus manager. `focused` is the caller's IsKeyboardFocusWithin - the same input
        /// Render() uses for `hideCursor`, so the two cannot drift apart.
        internal static bool ShouldRunCursorBlinkTimer(bool blinkEnabled, bool focused) =>
            blinkEnabled && focused;

        private void RefreshCursorBlinkTimerState() => RefreshCursorBlinkTimerState(GetEffectiveCursorBlinkEnabled());

        private void RefreshCursorBlinkTimerState(bool blinkEnabled)
        {
            bool shouldBlink = ShouldRunUiTimers() && ShouldRunCursorBlinkTimer(blinkEnabled, IsKeyboardFocusWithin);
            if (shouldBlink == _cursorBlinkTimer.IsEnabled)
            {
                return;
            }

            if (shouldBlink)
            {
                // Start solid so the cursor is immediately visible on focus, rather than
                // possibly resuming mid-blink in the hidden phase.
                _cursorBlinkPhase = true;
                _cursorBlinkTimer.Start();
            }
            else
            {
                _cursorBlinkTimer.Stop();
                // Leave the phase solid so a later focus gain cannot briefly show a hidden
                // cursor before the first tick.
                _cursorBlinkPhase = true;
            }
        }

        private void StopUiTimers()
        {
            if (!_uiTimersRunning) return;

            _renderTimer.Stop();
            _textBlink.Restart();
            _cursorBlinkTimer.Stop();
            _scrollAnimationTimer.Stop();
            // Nothing restarts this timer until the next wheel gesture, so a half-played
            // gesture must not linger as an in-flight target that blocks follow-output.
            _targetScrollOffset = _scrollOffset;
            _autoScrollTimer?.Stop();

            // A resize computed but not yet dispatched dies here, and nothing restarts this
            // timer - StartUiTimers deliberately does not. Remember that it happened so the
            // grid can be re-sent when the view becomes renderable again.
            if (_resizeThrottleTimer?.IsEnabled == true)
            {
                _resizeDispatchCancelled = true;

                // The latency clock dies with the dispatch it was timing. QueueResizeDispatch
                // only starts one when there is none, so leaving this set would bill the whole
                // hidden interval - seconds, or minutes - to the resize that eventually runs,
                // and RendererStatistics would report it as dispatch latency.
                _pendingResizeStartedAt = DateTime.MinValue;
            }

            _resizeThrottleTimer?.Stop();
            _uiTimersRunning = false;
            RendererStatistics.RecordTerminalViewTimersStopped();
        }

        // Set by Retire: the pane that owns this view was disposed, and no timer of this view may run again.
        private bool _retired;

        /// <summary>
        /// Stops every timer of this view for good, because its pane was disposed (#543). UI thread.
        /// </summary>
        /// <remarks>
        /// The timers otherwise stop only when the view leaves the visual tree, and a disposed pane can still be in it - a
        /// running timer would then keep the view, the pane and its window alive. Nothing starts one again afterwards:
        /// showing, focusing, scrolling or resizing the view.
        /// </remarks>
        internal void Retire()
        {
            _retired = true;
            ReleasePointerShapeCursors();
            _isUiRenderable = false;
            StopUiTimers();
            // Each of these can run without the render timer, and StopUiTimers stops nothing while that one is off.
            _cursorBlinkTimer.Stop();
            _scrollAnimationTimer.Stop();
            _autoScrollTimer?.Stop();
            _resizeThrottleTimer?.Stop();
            _metricsTimer.Stop();
            if (IsBellFlashActive) EndVisualFlash();
            CancelKittyAnimationWake();

            // And its glyph atlas and row pictures: the last draw operation still holding them disposes them (#644).
            _renderCaches.Release();
        }

        private bool ShouldRunUiTimers()
        {
            return !_retired &&
                   _isAttachedToVisualTree &&
                   IsVisible &&
                   IsEffectivelyVisible &&
                   Bounds.Width > 0 &&
                   Bounds.Height > 0;
        }

        private void RefreshUiTimerState()
        {
            bool shouldRun = ShouldRunUiTimers();
            _isUiRenderable = shouldRun;

            if (shouldRun)
            {
                StartUiTimers();
                if (_isDirty)
                {
                    InvalidateVisual();
                }
                return;
            }

            StopUiTimers();
        }
    }
}
