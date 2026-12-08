using Ntilde.Shell;
using Avalonia.Threading;
using Ntilde.VT;
using Ntilde.CommandAssist.ShellIntegration.Contracts;
using Ntilde.Pty;
using Ntilde.Mux;
using Ntilde.Shell.Mux;

namespace Ntilde.Controls
{
    /// <summary>
    /// Starting the pane's session: choosing the shell, creating the parser and the session, wiring their
    /// streams and lifecycle, and the files the kitty graphics protocol may read.
    /// </summary>
    public partial class TerminalPane
    {
        private void WireVisualFlash(AnsiParser parser)
        {
            // PTY output can outrun the dispatcher. Queue at most one request for this parser.
            int pending = 0;
            parser.OnVisualFlash = () =>
            {
                if (Interlocked.Exchange(ref pending, 1) != 0) return;
                this.Dispatcher.Post(() =>
                {
                    Volatile.Write(ref pending, 0);
                    if (!_disposed && Parser == parser) TermView.TriggerVisualFlash();
                });
            };
        }

        internal static string DetermineShellKind(string? shellCommand)
        {
            if (string.IsNullOrWhiteSpace(shellCommand))
            {
                return "unknown";
            }

            // Order matters: bash/zsh/fish must be matched before the generic
            // `sh` fallback because each contains "sh" as a substring.
            if (shellCommand.Contains("pwsh", StringComparison.OrdinalIgnoreCase) ||
                shellCommand.Contains("powershell", StringComparison.OrdinalIgnoreCase))
            {
                return "pwsh";
            }

            if (shellCommand.Contains("cmd", StringComparison.OrdinalIgnoreCase))
            {
                return "cmd";
            }

            if (shellCommand.Contains("bash", StringComparison.OrdinalIgnoreCase))
            {
                return "bash";
            }

            if (shellCommand.Contains("zsh", StringComparison.OrdinalIgnoreCase))
            {
                return "zsh";
            }

            if (shellCommand.Contains("fish", StringComparison.OrdinalIgnoreCase))
            {
                return "fish";
            }

            if (shellCommand.Contains("sh", StringComparison.OrdinalIgnoreCase))
            {
                return "sh";
            }

            return "unknown";
        }

        private (float? Width, float? Height) InitialMuxCellSize()
        {
            var presentation = BuildMuxPresentation();
            if (float.IsFinite(presentation.CellWidthPx) && float.IsFinite(presentation.CellHeightPx) &&
                presentation.CellWidthPx > 0 && presentation.CellHeightPx > 0)
                return (presentation.CellWidthPx, presentation.CellHeightPx);
            return (null, null);
        }

        private readonly object _localSixelRecordingGate = new();

        private void SyncLocalSixelCellSize()
        {
            if (Session is MuxClientSession) return;
            lock (_localSixelRecordingGate)
            {
                if (Parser is not { } parser || Session is MuxClientSession) return;
                double scale = TermView.EffectiveRenderScaling;
                var metrics = TermView.Metrics;
                double backingScale = Avalonia.Controls.TopLevel.GetTopLevel(TermView)?.RenderScaling ?? double.NaN;
                double pointScale = scale / backingScale;
                parser.CellSizeReports = new CellSizeReportMetrics(metrics.CellWidth * pointScale, metrics.CellHeight * pointScale,
                    backingScale, metrics.Ascent * pointScale)
                { FontSizePoints = TermView.FontSize * pointScale * 72.0 / 96.0 };
                if (!double.IsFinite(scale) || scale <= 0) scale = 1;
                float width = (float)(TermView.Metrics.CellWidth * scale);
                float height = (float)(TermView.Metrics.CellHeight * scale);
                if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 0 || height <= 0) return;
                if (Buffer?.SixelRasterPolicyVersion > 0)
                {
                    width = Math.Max(1, width);
                    height = Math.Max(1, height);
                }
                parser.SixelCellSizeOverride = new SixelCellSize(width, height);
                (Session as ITerminalRecordingCellMetrics)?.SetRecordingCellMetrics(width, height);
            }
        }

        private void InitializeSession(string? shell, TerminalProfile? profile, int cols, int rows, string? explicitArgs = null)
        {
            if (Session != null || Buffer == null) return;

            if (cols <= 0 || rows <= 0) return;

            // Update buffer to match view exactly before starting PTY
            Buffer.Resize(cols, rows);
            CreateAndWireParser();

            // Sync initial metrics
            float cw = TermView.Metrics.CellWidth;
            float ch = TermView.Metrics.CellHeight;
            if (cw > 0) Parser!.CellWidth = cw;
            if (ch > 0) Parser!.CellHeight = ch;
            SyncLocalSixelCellSize();

            // Setup Session.
            //
            // Deliberately IsNullOrWhiteSpace, not `??`: an EMPTY command is just as
            // unspawnable as a null one, and it is the value that actually reaches here in
            // practice. `ShellCommand` starts out as string.Empty and is fed straight back
            // into this method by the OnAttachedToVisualTree fallback and by Reconnect(),
            // and a restored pane whose persisted Command was empty arrives the same way.
            // With `??` all of those spawned "", which the native layer resolved to the
            // first %PATH% *directory* and reported as "Access is denied" against a path the
            // user never typed. The default shell is always spawnable, so preferring it over
            // a blank is strictly better than failing.
            string effectiveShell = string.IsNullOrWhiteSpace(shell) ? ShellHelper.GetDefaultShell() : shell;
            string args = explicitArgs ?? profile?.Arguments ?? "";
            InitializeSessionCore(effectiveShell, args, profile, cols, rows);
        }

        /// <summary>
        /// The <c>TERM</c> every direct pane's child is started with (the native PTY layer and the SSH options both pin it, and
        /// a test keeps them equal). A shell profile that changes TERM later is not reflected: this is what Ntilde gave the pane.
        /// </summary>
        internal const string ChildTerminalType = "xterm-256color";

        private int _pointerShapeGeneration;

        // Session-owned requests must not survive replacement, reconnect or exit. The generation
        // also rejects already queued callbacks when the exited parser remains attached to the buffer.
        private void ResetSessionPointerShapes()
        {
            _pointerShapeGeneration++;
            TermView.ResetPointerShapes();
        }

        /// <summary>
        /// Replaces <see cref="Parser"/> with a fresh <see cref="AnsiParser"/> and attaches this
        /// pane's handlers to it.
        /// </summary>
        /// <remarks>
        /// The handlers attached here are deliberately never removed, and that is safe for exactly
        /// one reason: a <b>new</b> parser is created on every call, so each one starts with an empty
        /// handler list and the previous parser becomes garbage along with its handlers. #102 read
        /// the missing <c>-=</c> calls as an accumulation bug on <c>Reconnect()</c>; they are not,
        /// because of this line.
        ///
        /// That makes the assignment load-bearing. Hoisting the parser out to reuse it across
        /// sessions — a reasonable-looking change — would silently double all of these on every
        /// reconnect, producing the duplicate bell/title symptom #102 describes, with no <c>-=</c>
        /// anywhere to fall back on. Split into its own method so that invariant can be asserted
        /// without spinning up a shell; see <c>PaneParserWiringTests</c>.
        /// </remarks>
        /// <param name="imagePolicy">
        /// A mux-backed pane's session image policy (#838): with it, Kitty and iTerm2 images are placed from their
        /// headers exactly as the daemon places them, and the GUI decodes them for display only.
        /// </param>
        internal void CreateAndWireParser(bool? forceConPtyFiltering = null, bool muxBacked = false, int imagePolicy = PersistentImagePolicy.Legacy, Func<string?, byte[]?>? muxFileReader = null)
        {
            if (Buffer == null) return;

            // A mux-backed pane shares the daemon's image geometry even though only the GUI
            // decodes the bitmaps: SIXEL always, Kitty and iTerm2 where the session's policy carries them.
            ResetSessionPointerShapes();
            Parser = new AnsiParser(Buffer, forceConPtyFiltering);
            if (!muxBacked && Buffer.SixelRasterPolicyVersion != 0) SyncLocalSixelCellSize();
            WireKittyClipboard(muxBacked);
            if (!muxBacked)
            {
                var pointerParser = Parser;
                int pointerGeneration = _pointerShapeGeneration;
                Parser.OnPointerShapeRequested = (shape, alternate) => this.Dispatcher.Post(() =>
                {
                    if (ReferenceEquals(Parser, pointerParser) && _pointerShapeGeneration == pointerGeneration) TermView.RequestPointerShape(shape, alternate);
                });
                Parser.OnPointerShapeReset = () => this.Dispatcher.Post(() =>
                {
                    if (ReferenceEquals(Parser, pointerParser) && _pointerShapeGeneration == pointerGeneration) TermView.ResetPointerShapes();
                });
            }

            // The GUI decodes the pixels while the headless parser applies the same geometry.
            Parser.ImageDecoder = CreateImageDecoder(muxBacked);
            Parser.RetainSixelSources = muxBacked;
            Parser.AllowNonSixelImages = !muxBacked;

            // A device reply is text on the PTY that the keyboard path never produced: DA1, a DSR
            // cursor report, an answerback. Nothing here can promise the shell's line editor was not
            // reading when the query arrived, so history capture stands down for the rest of the
            // line - but the accumulator is *not* poisoned outright, because a local pane is sent one
            // of these before the user has touched the keyboard (ConPTY and Clink both probe the
            // terminal while the first prompt is drawn) and a poison there disabled suggestion
            // insertion for the whole session. See MarklessSubmissionAccumulator's
            // _deviceReplyObserved for the full argument and the measurement. Subscribed here rather
            // than beside the SendInput handler in InitializeSessionCore so it exists whenever a
            // parser does, session or not.
            Parser.OnResponse += _ => _marklessSubmission.ObserveDeviceReply();

            // OSC 10/11 (fg/bg color query) answers come from the active theme; without this,
            // a freshly-created parser would fall back to AnsiParser's hardcoded defaults until
            // the next ApplySettings call (#265). Must use the same profile-merged theme
            // resolution as ApplySettings (via BuildEffectiveSettings) — using the global
            // _settings.ActiveTheme directly would clobber a per-profile theme override,
            // since this method runs after ApplySettings on pane init and on every
            // Reconnect().
            if (_settings != null)
            {
                var effectiveTheme = BuildEffectiveSettings(_settings).ActiveTheme;
                Parser.DefaultForeground = effectiveTheme.Foreground;
                Parser.DefaultBackground = effectiveTheme.Background;
            }

            // Kill switch (Blocker 2, #277 review): a freshly-created parser must start with
            // the query-reply gate in the same state TerminalView's encoder gate will be in,
            // same reasoning as the DefaultForeground wiring above.
            Parser.KittyKeyboardEnabled = _settings?.EnableKittyKeyboardProtocol ?? true;
            Buffer?.Modes.KittyKeyboard.SetSupportedFlags(muxBacked ? KittyKeyboardState.FlagDisambiguateEscapeCodes : KittyKeyboardState.SupportedFlags);
            // The GUI encodes modifyOtherKeys; a mux daemon may lower this before its snapshot (#829).
            Parser.AllowModifyOtherKeysLevelThree = !muxBacked;
            Buffer?.Modes.ModifyOtherKeys.SetSupported(true);

            // Native kitty graphics on Windows (ConPTY pass-through opt-in): a freshly-created
            // parser must match what ApplySettings will set, same reasoning as above.
            Parser.AllowNativeKittyGraphics = AllowsNativeKittyGraphics(muxBacked);
            // DECRQCRA reads the screen back, so it starts off unless the setting turns it on (direct panes only).
            Parser.AllowRectangleChecksumReport = !muxBacked && (_settings?.AllowRectangleChecksumReport ?? false);
            // The title reports hand a program's own title back as input, so they start off too (direct panes only), and
            // XTGETXRES termName answers with the TERM the pane's child was given (direct panes: local PTY and SSH).
            Parser.AllowTitleReport = !muxBacked && (_settings?.AllowTitleReport ?? false);
            Parser.TerminalTypeName = muxBacked ? null : ChildTerminalType;
            if (muxBacked) PersistentImagePolicy.Apply(Parser, imagePolicy); // every parser of the session decides alike

            // Kitty t=f (file transport) reads happen through this delegate so the VT layer
            // never touches disk itself. Confinement: absolute paths only, must resolve under
            // the user's temp directory (where clients like terminal-browser stage raw frames),
            // with a hard size cap - the path arrives from the remote stream, so it is
            // attacker-controlled input, not a filename to trust.
            //
            // Local sessions only: on an SSH pane the path names a file on the REMOTE host, and
            // reading a same-named local file would fabricate frames (or just fail). Leaving
            // the delegate null makes t=f probes answer ERR, so remote clients fall back to
            // inline payloads, which are self-contained.
            // A mux-backed pane never decodes images (above), so it has nothing to read either.
            Parser.ReadFileBytes = ResolveKittyFileReader(muxBacked, imagePolicy, muxFileReader);

            WireVisualFlash(Parser);
            Parser.OnBell += () =>
            {
                this.Dispatcher.Post(() =>
                {
                    TermView.TriggerBell();
                    BellReceived?.Invoke(this);
                });
            };
            // OSC 52 clipboard write (issue #268). AnsiParser always raises this event
            // (VT stays policy-free); the settings gate lives here, checked at invocation
            // time so a live ApplySettings toggle takes effect immediately without needing
            // to re-wire the parser. Read (query) is handled entirely inside the parser via
            // an OnResponse denial reply and never reaches this handler.
            var clipboardParser = Parser;
            // XTGETTCAP Ms follows the same gate. A mux-backed pane leaves it unset: its replies
            // come from the daemon's parser, which cannot know what an attached client accepts.
            if (!muxBacked)
                Parser.ClipboardWriteAvailable = () => _settings == null || BuildEffectiveSettings(_settings).AllowOsc52ClipboardWrite;
            Parser.OnClipboardWrite += (target, data) =>
            {
                // Resolved through BuildEffectiveSettings rather than off raw _settings, matching
                // the #277 precedent below in ApplySettings: BuildEffectiveSettings copies this
                // bool straight through today, so the two are equivalent, but the moment a
                // per-profile / SSH-scoped override lands, reading the global would silently gate
                // on the wrong value (PR #280 review). Still read at invocation time so a live
                // ApplySettings toggle takes effect without re-wiring.
                // A null _settings means "not configured yet" and defaults to allow, consistent
                // with TerminalSettings.AllowOsc52ClipboardWrite's own default.
                bool allowed = _settings == null || BuildEffectiveSettings(_settings).AllowOsc52ClipboardWrite;
                if (TryHandlePrivateClipboardWrite(clipboardParser, target, data, allowed)) return;
                if (!allowed) return;

                // Lossy by design: invalid UTF-8 in the payload becomes U+FFFD rather than being
                // rejected, matching how other terminals treat OSC 52 as text. GetString does not
                // throw for malformed input, so there is nothing to catch here - if this should
                // ever reject non-UTF-8 instead, it needs a throwing decoder, not a try/catch.
                string text = System.Text.Encoding.UTF8.GetString(data);

                // Bumped only once the gate above has passed, i.e. exactly when this handler is
                // actually about to reach the clipboard. Gives PaneParserWiringTests a synchronous
                // seam to assert "setting off -> clipboard not touched" without needing a real
                // UI-thread TopLevel/Clipboard in tests. Deliberately a plain non-atomic increment
                // on the PTY thread: it is a single-writer test seam, not a metric, so don't read
                // it as one.
                _clipboardWriteAttemptsForTest++;
                this.Dispatcher.Post(() =>
                {
                    _ = TermView.SetClipboardTextAsync(text);
                });
            };
            Parser.OnWorkingDirectoryChanged += cwd =>
            {
                _streamWorkingDirectory = cwd;
                _shellLifecycleTracker?.HandleWorkingDirectoryChanged(cwd);
                Guid? cwdStream = _shellStreamId;
                this.Dispatcher.Post(() =>
                {
                    if (IsStaleStream(cwdStream)) return; // the pane follows another shell now
                    HandleWorkingDirectoryChanged(cwd);
                });
            };
            Parser.OnTitleChanged += title =>
            {
                this.Dispatcher.Post(() =>
                {
                    CurrentOscTitle = title;
                    TitleChanged?.Invoke(this, title);
                });
            };
            Parser.OnDesktopNotification += text =>
            {
                this.Dispatcher.Post(() =>
                {
                    OscNotificationReceived?.Invoke(this, text);
                });
            };
            Parser.OnTitledDesktopNotification += (title, body) =>
            {
                this.Dispatcher.Post(() =>
                {
                    OscTitledNotificationReceived?.Invoke(this, title, body);
                });
            };
            Parser.OnProgressReported += (state, percent) =>
            {
                // State 0 is the ONLY withdrawal edge (Codex review, PR #500). An
                // unknown/future state is ignored rather than mapped to a withdrawal:
                // clearing a live indicator because the client speaks a dialect this
                // build doesn't know would throw away real progress. FromOsc returns
                // null for both, so the distinction is made here, before the post.
                if (state == 0)
                {
                    this.Dispatcher.Post(() => ProgressReported?.Invoke(this, null));
                    return;
                }

                if (TerminalProgressReport.FromOsc(state, percent) is not { } report)
                {
                    return;
                }

                this.Dispatcher.Post(() =>
                {
                    ProgressReported?.Invoke(this, report);
                });
            };
            Parser.OnPromptReady += () =>
            {
                // A retired session's parser may still be parsing when the pane reconnects: its marks are neither counted nor
                // delivered (the reconnect's snapshot says where that stream stands, and replays whatever it holds above the
                // count), so no mark is delivered that the next snapshot would raise again.
                if (CallbackIsFromRetiredSession) return;
                _shellPhase = TerminalShellIntegrationState.PhasePrompt;
                _shellSeq++;
                NoteShellIntegrationMarkObserved();
                _shellLifecycleTracker?.HandlePromptReady();
                _agentRegistration?.StatusMachine.NotifyPromptReady();
            };
            Parser.OnCommandAcceptedWithMetadata += (commandText, reportedCommandLine) =>
            {
                if (CallbackIsFromRetiredSession) return;
                _shellPhase = TerminalShellIntegrationState.PhaseRunning;
                _shellSeq++;
                _commandOpen = true;
                _runningCommandIsUnseen = _shellMarkReplay == ShellMarkReplay.UnseenCommand;

                NoteShellIntegrationMarkObserved();


                // OSC 133;C is the only moment the output region's *start* can be established: the
                // input line is still on screen and the mark that describes it is still live, so
                // "the row after the last row of the input" is answerable. One frame later the
                // shell has echoed a newline and started printing, and nothing on the grid says
                // where that began. Runs here on the parse thread, synchronously, for the same
                // reason - a UI-thread hop would read a grid the parser has moved on from.
                //
                // Not for a mark replayed after a restore (ReconcileShellIntegration): that C is long
                // past, the cursor is nowhere near the input line, and the restore has already put
                // the region's start where the daemon took it at the real C.
                if (_shellMarkReplay == ShellMarkReplay.None)
                {
                    CaptureCommandOutputRegionStart();
                }
                else
                {
                    _agentOutputTracker?.NotifyCommandAccepted();

                    // The text of a command this pane never saw accepted is not known, and what is
                    // remembered is some earlier command's: it must not be reported as this one.
                    if (ReplayingUnseenCommand) _lastRelevantCommandText = null;
                }

                // Only overwritten when the mark carried text. A bare `133;C` (legal FinalTerm, and
                // what several third-party remote snippets emit) arrives with null, and clearing
                // here would throw away the command the grid/heuristic path already read at Enter -
                // which on those shells is the only source Fix mode has.
                //
                // Gated on the setting for the same reason the latch above is: with shell
                // integration off, a C payload written by the far end of an SSH connection (or by a
                // local `cat` of a crafted file) must not become the command Fix mode and the
                // long-command notification talk about.
                if (!string.IsNullOrWhiteSpace(commandText) && IsShellIntegrationConsumptionEnabled)
                {
                    _lastRelevantCommandText = commandText.Trim();
                }

                // The tracker hears every C, replayed ones too: a submission is what clears the Command Assist surface,
                // and one made from another window, in output this pane skipped, is still a submission. For the cycle
                // A command this pane never saw accepted (the cycle that stands for skipped ones, or one a restore
                // found running) gets no D from here (below), so the clock this starts is dropped again: nothing may
                // be timed from a mark raised at the moment of a resync.
                _shellLifecycleTracker?.HandleCommandAccepted(commandText);
                if (ReplayingUnseenCommand) _shellLifecycleTracker?.ForgetCommandStart();

                // OSC 133;C is the execution-start edge: the line editor is closed and the
                // shell is about to run the command. (OSC 133;B, below, only says the prompt
                // finished printing -- the shell is idle waiting for input at that point, so
                // driving "running" off B would report every idle prompt as a busy session.)
                //
                // Status machine is notified synchronously on the parser path so
                // command-lifecycle signals keep their emission order relative to
                // OnCommandStarted/OnPromptReady (the UI post below would let a
                // snapshot briefly see AwaitingInput with CurrentCommand set).
                // E is status metadata; only the existing C payload can reach Command Assist.
                _agentRegistration?.StatusMachine.NotifyCommandAccepted(commandText, reportedCommandLine);
                _agentRegistration?.StatusMachine.NotifyCommandStarted();
                _lastCommandStartedAtUtc = DateTimeOffset.UtcNow;
                Guid? startedStream = _shellStreamId;
                this.Dispatcher.Post(() =>
                {
                    if (IsStaleStream(startedStream)) return; // the pane follows another shell now
                    LastExitCode = null;
                    CommandStarted?.Invoke(this);
                });
            };
            Parser.OnCommandStarted += mark =>
            {
                if (CallbackIsFromRetiredSession) return;
                _shellPhase = TerminalShellIntegrationState.PhaseInput;
                _shellSeq++;

                // OSC 133;B == prompt end / start of user input. The mark position is the
                // anchor Command Assist uses to read the live command line out of the grid.
                // B rides inside the prompt string, so it is re-emitted on every prompt the
                // shell *prints* (a new prompt, clear, zle reset-prompt) with fresh
                // coordinates: keep the newest one rather than the first. It is NOT re-emitted
                // on a window resize - PSReadLine (measured on 2.3) repaints the input line
                // without re-running the prompt function, and zsh/fish behave the same unless
                // the user wired a resize hook. That is why the mark has to survive the reflow
                // a resize triggers rather than waiting to be replaced; see
                // TerminalBuffer.CommandStartMark, which is where this now lives.
                NoteShellIntegrationMarkObserved();

                // The mark is not written here any more: AnsiParser publishes it into the buffer
                // together with the command-input window, before this callback runs, so the pair can
                // never be observed half-updated (Codex P2 on #448). LatestCommandStartMark remains
                // as the pane's reader of it.
                _shellLifecycleTracker?.HandleCommandStarted(new ShellMarkPosition(
                    Row: mark.Row,
                    Column: mark.Column,
                    AbsoluteRow: mark.AbsoluteRow,
                    IsAltScreen: mark.IsAltScreen,
                    Generation: mark.Generation));
            };
            Parser.OnCommandFinished += exitCode =>
            {
                if (CallbackIsFromRetiredSession) return;
                // A replayed D, or the real D of a command a restore found running, is not timed from this pane's
                // clock: the agent status carries the daemon's duration for that command when there is one.
                // The real D of a command a restore found running may report its own duration, which only the detailed
                // callback carries: the agent status hears that one there (below), right after this.
                if (_shellMarkReplay == ShellMarkReplay.None && !_runningCommandIsUnseen)
                {
                    _agentRegistration?.StatusMachine.NotifyCommandFinished(exitCode);
                }
                else if (_shellMarkReplay != ShellMarkReplay.None)
                {
                    _agentRegistration?.StatusMachine.NotifyCommandFinishedUntimed(exitCode, _replayedCommandDuration);
                }

                // The Agent Output panel's final read must happen here, on the parse thread: D is
                // the last instant the grid still holds the command's output, and a debounced
                // background read would race the next prompt painting over the tail. Bounded by
                // the same budget as every other read. OnCommandFinishedDetailed (below) clears
                // the tracked marks after this.
                //
                // A D replayed after a restore (ReconcileShellIntegration) reads nothing: the region the buffer
                // marks then is the snapshot's - the running command's, if one runs - and never this command's.
                // The region just ends.
                if (_shellMarkReplay == ShellMarkReplay.None)
                {
                    _agentOutputTracker?.NotifyCommandFinished();
                }
                else
                {
                    _agentOutputTracker?.Reset();
                    this.Dispatcher.Post(() => _agentOutput?.ClearStreaming()); // the panel must not go on saying "streaming"
                }

                // Captured here, on the parse thread, and only for a failure. By the time the UI
                // post below runs, the shell has painted the next prompt over the last rows of the
                // output and may already be running the next command; D is the last instant at
                // which the region is still on the grid. The success path pays nothing - no read,
                // no redaction - because there is nothing for Fix mode to say about it.
                //
                // Not for a D replayed after a restore: the grid no longer holds that command's output, and the region the
                // buffer marks is the snapshot's, which may be a later command's.
                string? outputTail = _shellMarkReplay == ShellMarkReplay.None ? TryCaptureFailureOutputTail(exitCode) : null;
                // A replayed D's text is read now: a replayed C after it clears the field before the post below runs. A live D's
                // is read when the post runs (commandTextKnown false), since the UI records the text a textless C leaves
                // to Enter's own handling, which can be later than a fast failing D.
                bool replaying = _shellMarkReplay != ShellMarkReplay.None;
                string? failedCommandText = replaying ? _lastRelevantCommandText : null;
                _lastFailureOutputTailForTest = outputTail;

                // A command replayed after a restore that this pane never saw accepted
                // (ReconcileShellIntegration) ended with this code, and the pane says so; but the
                // history entry and the failure insight are about a command whose text it knows,
                // and for this one it knows none.
                //
                // The same goes for the real D of a command a restore found running. What is passed on for these is the
                // end alone, with no result: with no tracker armed that closes the pending history entry, which is the
                // command the user submitted here, so that no later command's D can patch it.
                bool unknownCommand = ReplayingUnseenCommand || _runningCommandIsUnseen;

                Guid? finishedStream = _shellStreamId;
                this.Dispatcher.Post(() =>
                {
                    if (IsStaleStream(finishedStream)) return; // the pane follows another shell now
                    if (exitCode.HasValue)
                    {
                        LastExitCode = exitCode.Value;
                    }

                    CommandFinished?.Invoke(this, exitCode);
                    // For a command this pane never saw accepted only the end is passed on (no result: see the tracker's
                    // completion in OnCommandFinishedDetailed), which closes the pending history entry when no tracker is armed.
                    _ = HandleCommandAssistCompletionAsync(
                        unknownCommand ? null : exitCode, unknownCommand ? null : outputTail, failedCommandText, commandTextKnown: replaying,
                        workingDirectoryKnown: replaying);
                });
            };
            Parser.OnCommandFinishedDetailed += (exitCode, durationMs) =>
            {
                // OSC 133;D == the command finished, so the B mark that anchored its input line
                // no longer points at an input line: everything from it down is command output.
                // Dropping it here closes the window in which the grid reader would happily
                // return output as "the live command line" -- until the next prompt re-emits B,
                // there is nothing truthful to read, and "no mark" is the honest answer.
                //
                // D rather than C (CommandExecuted) deliberately: in one B -> C -> D cycle, C
                // fires the instant the user submits, while the input line is still on screen and
                // still exactly what the mark describes. Clearing on C would blind the reader for
                // the whole run of the command, including the submission edge that Phase 1c reads
                // the final command text on. GridQueryReader.MaxSpanRows stays as a backstop for
                // shells that emit B without a matching D, but it is no longer the only guard.
                if (CallbackIsFromRetiredSession) return;
                _shellPhase = TerminalShellIntegrationState.PhaseFinished;
                _shellSeq++;
                _commandOpen = false;
                NoteShellIntegrationMarkObserved();

                // The output region ends here too. OnCommandFinished (above, same OSC 133;D)
                // has already read it; holding the mark past this point would let the *next*
                // failure read a region that starts inside this command's output.
                //
                // Not for a mark replayed after a restore (ReconcileShellIntegration): the marks the
                // buffer holds then are the restored ones, which already say what followed this D -
                // the next prompt's B mark, when the shell is back at its prompt.
                if (_shellMarkReplay == ShellMarkReplay.None)
                {
                    Buffer?.ClearTrackedShellMarks();
                }

                // Not for a command this pane never saw accepted (the cycle that stands for skipped ones, or the real D
                // of one a restore found running): the tracker's completion closes the pending history entry, and
                // that entry is whatever the user last submitted here.
                if (!ReplayingUnseenCommand && !_runningCommandIsUnseen)
                {
                    // A replayed D is not happening now: with no duration from the daemon, none is measured to now.
                    _shellLifecycleTracker?.HandleCommandFinished(exitCode, durationMs, measureIfUnreported: _shellMarkReplay == ShellMarkReplay.None);
                }
                else
                {
                    // Its end is still an end: whatever history entry is pending is the command the user submitted here (a
                    // command whose C fell in skipped output), and it must not wait for a later command's D to patch it. It
                    // is closed with no result: the exit code is for a command whose text this pane does not have.
                    _shellLifecycleTracker?.HandleCommandFinished(exitCode: null, durationMs: null, measureIfUnreported: false);
                }

                // Long-command completion (A2 PR4): the pane only applies the
                // mechanical threshold; opt-in + focus policy lives in the window.
                var startedAt = _lastCommandStartedAtUtc;
                _lastCommandStartedAtUtc = null;
                bool unseenCommand = _runningCommandIsUnseen || ReplayingUnseenCommand; // not one the user started in this pane
                if (_runningCommandIsUnseen && _shellMarkReplay == ShellMarkReplay.None)
                {
                    // Its real D: the duration the shell reports, if any, and never one measured from the restore.
                    _agentRegistration?.StatusMachine.NotifyCommandFinishedUntimed(
                        exitCode, DurationOf(durationMs));
                }

                _runningCommandIsUnseen = false;
                TimeSpan? duration = durationMs.HasValue
                    ? DurationOf(durationMs)
                    : startedAt.HasValue && _shellMarkReplay == ShellMarkReplay.None ? DateTimeOffset.UtcNow - startedAt.Value : null;
                if (!unseenCommand && duration is { } d && LongCommandNotificationPolicy.QualifiesAsLong(d))
                {
                    var commandText = _lastRelevantCommandText;
                    Guid? longStream = _shellStreamId;
                    this.Dispatcher.Post(() =>
                    {
                        if (!IsStaleStream(longStream)) LongCommandCompleted?.Invoke(this, commandText, exitCode, d);
                    });
                }
            };
        }

        private static Ntilde.Rendering.SkiaImageDecoder CreateImageDecoder(bool deferSixel) => new() { DeferSixelDecoding = deferSixel };

        private bool AllowsNativeKittyGraphics(bool muxBacked) =>
            !muxBacked && (_settings?.AllowNativeKittyGraphics ?? true);

        /// <summary>
        /// The <c>t=f</c> reader: a direct pane reads the file itself (an SSH pane cannot: its files are remote). A mux-backed pane never opens a file, since the path names one on the
        /// daemon's host; under an image policy that carries file transport (#887) it takes what the daemon read from its session, and below it has no reader (<c>t=f</c> answers <c>ERR</c>).
        /// </summary>
        private Func<string, byte[]?>? ResolveKittyFileReader(bool muxBacked, int imagePolicy, Func<string?, byte[]?>? muxFileReader)
        {
            if (muxBacked) return PersistentImagePolicy.AllowsFileTransport(imagePolicy) && muxFileReader is not null ? path => muxFileReader(path) : null;
            return Profile is { Type: ConnectionType.SSH } ? null : ReadKittyTransportFile;
        }

        /// Spawns the session and wires the handlers that depend on it. Split out of
        /// <c>InitializeSession</c> alongside <see cref="CreateAndWireParser"/>; no behaviour change.
        internal void InitializeSessionCore(string effectiveShell, string args, TerminalProfile? profile, int cols, int rows)
        {
            // The reset first: it waits for a restore still in progress, which goes on with the tracker it started with.
            ResetStreamState();
            _shellLifecycleTracker = null;
            _isShellIntegrationActive = false;
            _hasObservedShellIntegrationMark = false;
            _shellIntegrationEnvOverrides = null;
            // The Agent Output tracker's heuristic region mark belongs to the shell that is going
            // away; drop it with the rest of the per-session state.
            _agentOutputTracker?.Reset();
            // A restart or a profile switch reaches here; the pending line belonged to the shell
            // that is going away.
            _marklessSubmission.Reset();
            Buffer?.ClearTrackedShellMarks();

            _lastFailureOutputTailForTest = null;

            // Update SFTP Menu Visibility
            // If it's not an SSH session, detach the context menu entirely to avoid "tiny empty box" artifacts
            if (profile == null || profile.Type != ConnectionType.SSH)
            {
                RootGrid.ContextMenu = null;
            }

            UpdateRemoteFilesSidebarEntryPointState();

            string startingDir = profile?.StartingDirectory ?? "";
            // Whatever comes next registers on its own attach (a reattach of the same session too).
            UnregisterRemoteMuxSession();
            Session = null;
            // MuxEndpoint is reset below, once it is known whether a pending id stays pending (a plain
            // SSH pane's does, and the endpoint must go on naming it: Phase 4 spec §5).
            // Set again below only once a session is wired; every early return (a spawn that threw,
            // a failed SSH connect) must leave the view resizing its own buffer, not waiting for a
            // stream resize from a mux session that is gone.
            TermView.DefersBufferResizeToSession = false;
            // Reset for every session, not only mux ones: a reconnect can land on a local fallback,
            // and a stale flag would make every Enter reconnect.
            _muxConnectionLost = false;
            _muxReconnecting = false;
            _muxReleasedForRestart = false;
            _remoteInputHintShown = false;
            // A remote result still on its way belongs to the spawn this one replaces (Phase 4 spec §7.4).
            _remoteConnecting = false;
            _remoteGen++;
            bool muxPreviousLost = false;
            _agentRegistration?.SetLifecycle(null);
            try
            {
                // A combined command carries its arguments inline ("zsh -l"). The split lives in
                // ShellHelper because ResolveExecutableOrDefault has to make the same call when it
                // decides whether a command is runnable, and when the two split differently they
                // disagreed about what was being launched: this code cut at the first literal space,
                // so a quoted executable whose path contains spaces
                // ("C:\Program Files\PowerShell\7\pwsh.exe" -NoLogo) passed the resolver's check and
                // was then spawned here as `"C:\Program`.
                if (ShellHelper.TrySplitCommandLine(effectiveShell, out string cmdPart, out string argPart))
                {
                    effectiveShell = cmdPart;
                    args = (argPart + " " + args).Trim();
                }

                ShellCommand = effectiveShell;
                ShellArgs = args;

                if (profile == null || profile.Type != ConnectionType.SSH)
                {
                    // Like the launch plan below, a launch-time detail: applied after ShellArgs is
                    // captured so the persisted arguments stay what the user configured.
                    args = ShellHelper.ApplyLoginShellConvention(effectiveShell, args, OperatingSystem.IsMacOS());
                    ApplyShellIntegrationLaunchPlan(profile, ref effectiveShell, ref args, startingDir);

                    // ShellCommand/ShellArgs are deliberately NOT updated with the merged
                    // command line. SessionManager persists them, and a launch plan written
                    // back to disk is a trap: on the next launch the provider sees its own
                    // -File / -EncodedCommand in the incoming arguments, takes the "the user
                    // supplied a script" bail-out, and passes the stale line through — so
                    // integration silently stops and the old bootstrap is launched forever.
                    // Every launch re-saves it, so it never recovers on its own.
                    //
                    // They hold what the USER configured; the merge is a launch-time detail
                    // that `args` carries into the session below. A relaunch re-runs the plan
                    // from the user's arguments, which is what makes it self-correcting.
                }
                else
                {
                    ArmRemoteShellIntegrationTracker(profile);
                }

                bool isSsh = profile != null && profile.Type == ConnectionType.SSH;
                var initialCellSize = InitialMuxCellSize();
                var initialColors = BuildMuxPresentation();
                var request = new TerminalSessionRequest(
                    Command: effectiveShell,
                    Arguments: args,
                    StartingDirectory: startingDir,
                    Cols: cols,
                    Rows: rows,
                    EnvironmentOverrides: _shellIntegrationEnvOverrides,
                    SkipPowerShellPostLaunchInit: _isShellIntegrationActive,
                    Ssh: isSsh
                        ? new SshSessionDescriptor(
                            ProfileId: profile!.Id,
                            DiagnosticsLevel: (int)_sshDiagnosticsLevel,
                            InteractionHandler: SshPromptsForNewConnection(),
                            NativeSshEnabled: _settings?.ExperimentalNativeSshEnabled ?? false)
                        {
                            Interactive = !OpenedByAgent,
                        }
                        : null)
                {
                    KittyKeyboardSupportedFlags = (_settings?.EnableKittyKeyboardProtocol ?? true) ? KittyKeyboardState.SupportedFlags : 0,
                    MaxHistory = initialColors.MaxHistory,
                    CellWidthPx = initialCellSize.Width,
                    CellHeightPx = initialCellSize.Height,
                    DefaultBg = initialColors.DefaultBg,
                    DefaultFg = initialColors.DefaultFg,
                    CursorColor = initialColors.CursorColor,
                    SelectionFg = initialColors.SelectionFg,
                    SelectionBg = initialColors.SelectionBg,
                    AnsiPalette = initialColors.AnsiPalette,
                };

                // Phase 4 spec §7.4: an SSH pane whose profile persists its remote sessions goes to that
                // profile's remote daemon, and takes its pending id as a local pane does. Any other SSH
                // pane is plain SSH and leaves the id pending.
                MuxTerminalSessionFactory? remote = isSsh && SessionFactory is MuxTerminalSessionFactory persistent && persistent.RoutesRemote(request)
                    ? persistent
                    : null;
                bool plainSsh = isSsh && remote is null;
                if (plainSsh && _muxReattachId is Guid dropped)
                {
                    // A remote pane's dropped session, now respawning as plain SSH (its profile stopped persisting):
                    // the id stays pending where the session file reads it - a share's with its flag, and so let go below.
                    if (MuxSessionIdToRestore is null)
                    {
                        MuxSessionIdToRestore = dropped;
                        MuxAttachSharedToRestore = _muxReattachShared;
                    }

                    _muxReattachId = null;
                    _muxReattachShared = false;
                }

                if (plainSsh) LetGoOfPendingShareOnPlainSsh();

                bool attachShared = TakeMuxAttachShared(plainSsh); // before TakeMuxSessionIdToRestore clears the id
                Guid? existingMuxSessionId = TakeMuxSessionIdToRestore(plainSsh);
                request = request with
                {
                    ExistingMuxSessionId = existingMuxSessionId,
                    AttachShared = attachShared,
                    // Its own dropped session: its dead connection may still hold it, so take it back shared.
                    ReattachAfterDrop = remote is not null && existingMuxSessionId is not null && _muxReattachAfterDrop,
                };

                // The endpoint names a pending id while one is left; otherwise the new session sets it.
                if (MuxSessionIdToRestore is null) MuxEndpoint = null;
                if (remote is null)
                {
                    _muxReattachAfterDrop = false;
                    FollowRemoteHost(null);
                }
                else
                {
                    BeginRemoteSession(remote, request, profile!);
                    return;
                }

                if (isSsh)
                {
                    try
                    {
                        // Plain SSH, decided above: a mux factory is not asked to route it again here, on the UI thread.
                        Session = SessionFactory is MuxTerminalSessionFactory muxFactory
                            ? muxFactory.CreateNotPersistent(request)
                            : SessionFactory.Create(request);
                        ShellCommand = Session.ShellCommand;
                        ShellArgs = string.Empty;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[TerminalPane] SSH connection failed for '{profile!.Name}': {ex.Message}");
                        WriteBanner($"\r\n[ERROR] SSH Connection Failed: {SanitizeBannerValue(ex.Message)}\r\n");

                        // Fail loudly: Do not fall back to RustPtySession with missing arguments.
                        return;
                    }
                }
                else
                {
                    Session = CreateLocalSession(request, out muxPreviousLost);
                    if (Session is null)
                    {
                        // DaemonUnreachable: the shell this pane reopens is still in the daemon.
                        // CreateLocalSession kept its id and wrote the retry banner; nothing to wire.
                        // ShareEnded: the chosen shell is gone; the window closes this pane.
                        return;
                    }
                }

                WireSessionLifecycle(Session, profile);
            }
            catch (Exception ex)
            {
                // Graceful failure: Log and show in terminal
                System.Diagnostics.Debug.WriteLine($"[TerminalPane] Failed to spawn session: {ex.Message}");
                WriteBanner($"\r\n[ERROR] Failed to spawn process: {SanitizeBannerValue(effectiveShell)}\r\n[DETAILS] {SanitizeBannerValue(ex.Message)}\r\n");
                return;
            }

            if (Session is not { } spawned) return; // every path above that leaves none returned already
            WireSessionStream(spawned, muxPreviousLost);
        }

        /// <summary>
        /// UI thread, right after <paramref name="session"/> became <see cref="Session"/>: the view sends
        /// to it, its exit reaches <see cref="HandleSessionExit"/>, and the registries hear about it.
        /// </summary>
        private void WireSessionLifecycle(ITerminalSession session, TerminalProfile? profile)
        {
            if (session is not MuxClientSession && UseBufferSixelPolicy(SixelRasterPolicy.PresenterNativeVersion))
                CreateAndWireParser();
            TermView.SetSession(session);
            SyncLocalSixelCellSize();
            session.OnExit += code =>
            {
                this.Dispatcher.Post(() =>
                {
                    HandleSessionExit(session, code);
                });
            };
            // A session on a remote daemon registers once its attach is through, with its host's password scope
            // (RegisterRemoteMuxSession, Phase 5 spec R8); a local daemon's never does.
            if (session is not MuxClientSession) RegisterActiveSshSession(session, profile);
            UpdateCommandAssistContext();


        }

        /// <summary>
        /// UI thread, after <see cref="WireSessionLifecycle"/>: the session's output reaches the parser, the
        /// parser's replies reach the session (unless it answers them itself), and a mux session is wired
        /// and attached, last (spec §8).
        /// </summary>
        private void WireSessionStream(ITerminalSession session, bool muxPreviousLost)
        {
            // Wire up Output. CreateAndWireParser, which session start runs first, sets Parser, and nothing
            // sets it back to null.
            void ApplyOutput(string text, TerminalOutputChunk chunk, ReadOnlySpan<byte> outputBytes)
            {
                lock (_localSixelRecordingGate)
                {
                    if (!ReferenceEquals(Session, session) || Parser is not { } parser) return;
                    if (chunk.ResetDecoder) parser.RestoreOutputTail(default);
                    t_parsingSession = session;
                    try
                    {
                        if (chunk.RecordAtHost && session is RustPtySession { RecordsOutput: true } localRecorder &&
                            parser.RequestColumnResize is not null)
                        {
                            if (!ProcessRecordedOutput(parser, localRecorder, chunk.Bytes)) return;
                        }
                        else if (!outputBytes.IsEmpty)
                        {
                            if (chunk.RecordAtHost) (session as ITerminalRecordingBoundary)?.RecordOutputAtHostBoundary(chunk.Bytes);
                            if (!parser.ProcessBytes(outputBytes)) return;
                        }
                        else
                        {
                            if (text.Length == 0) return;
                            parser.Process(text);
                        }
                    }
                    catch (OperationCanceledException) when (session is RustPtySession localSource &&
                        !IsCurrentColumnResizeSource(localSource, parser))
                    {
                        // A reconnect or exit may retire the source while a column request
                        // yields the output batch to the dispatcher. Drop its remaining bytes.
                        return;
                    }
                    finally
                    {
                        t_parsingSession = null;
                    }
                }
                NoteSessionOutputApplied();
                QueueOutputUiRefresh();
            }

            if (session is RustPtySession local && Profile?.Type != ConnectionType.SSH && Parser is { } localParser)
            {
                localParser.ResetColumnMode();
                localParser.RequestColumnResize = cols => RequestColumnResize(local, localParser, cols);
                WireScrollbackViewRequests(local, localParser);
            }

            // Wire up Parser responses (e.g. DA1). The accumulator invalidation for these lives in
            // CreateAndWireParser, next to the parser's other observers.
            //
            // Skipped for a session that answers device queries itself: a multiplexer-attached
            // pane runs a second, downstream parser over a stream whose authoritative parser is
            // in the daemon, and both replying means the child gets two answers to one query.
            // The ObserveDeviceReply observer in CreateAndWireParser deliberately stays wired
            // either way - it only invalidates a local heuristic and writes nothing to the child.
            if (!SessionAnswersDeviceQueries(Session) && Parser is { } replyParser)
            {
                replyParser.OnResponse += response =>
                {
                    var current = Session;
                    if (current is ITerminalDeviceReplySink replies)
                    {
                        if (current is ITerminalByteInput { SupportsRawC1Replies: true }
                            && replyParser.Encode8BitReply(response) is { } wireBytes)
                            replies.TrySendDeviceReply(response, wireBytes);
                        else
                            replies.TrySendDeviceReply(response);
                    }
                    else current?.SendInput(response);
                };
            }

            if (session is ITerminalRecordingBoundary boundary)
            {
                boundary.SetRecordingSixelRasterPolicy(Buffer?.SixelRasterPolicyVersion ?? 0);
                boundary.SubscribeTerminalOutput((text, chunk) => ApplyOutput(text, chunk, chunk.Bytes.Span));
            }
            else if (session is MuxClientSession mux)
                mux.OutputBytesReceived += bytes => ApplyOutput(string.Empty, default, bytes);
            else session.OnOutputReceived += text => ApplyOutput(text, default, default);

            PublishAgentSessionLifecycle(session);
            WireReusedTermViewHandlers();
            WireStreamOrderedSession(muxPreviousLost);
        }

        private void WireScrollbackViewRequests(RustPtySession session, AnsiParser parser)
        {
            // Counts add from the first request's history tail until input, a
            // screen switch, or history replacement makes those requests stale.
            var gate = new object();
            (int Lines, long Generation, long Tail, long Revision) pending = default;
            parser.OnScrollbackViewUp = (lines, generation, tail) =>
            {
                long revision = TermView.OutputScrollRevision;
                lock (gate)
                {
                    bool queued = pending.Lines > 0;
                    if (queued && pending.Generation == generation && pending.Revision == revision)
                        pending.Lines = (int)Math.Min(int.MaxValue, (long)pending.Lines + lines);
                    else
                        pending = (lines, generation, tail, revision);
                    if (queued) return;
                }

                Dispatcher.Post(() =>
                {
                    (int Lines, long Generation, long Tail, long Revision) request;
                    lock (gate)
                    {
                        request = pending;
                        pending = default;
                    }

                    if (!_disposed && ReferenceEquals(Session, session) && ReferenceEquals(Parser, parser) &&
                        !session.StoppingToken.IsCancellationRequested)
                        TermView.ScrollUpFromOutput(request.Lines, request.Generation, request.Tail, request.Revision);
                });
            };
        }

        private static bool ProcessRecordedOutput(AnsiParser parser, RustPtySession session, ReadOnlyMemory<byte> output)
        {
            int written = 0;
            return parser.ProcessBytes(output.Span, (offset, decision) =>
            {
                if (offset > written) session.RecordOutputAtHostBoundary(output[written..offset]);
                written = offset;
                if (decision is { } resize)
                    session.RecordColumnResize(resize.Columns, resize.Rows, resize.InitiallyAllowed, resize.CsiParameters);
            });
        }

        private bool IsCurrentColumnResizeSource(RustPtySession session, AnsiParser parser) =>
            ReferenceEquals(Session, session) && ReferenceEquals(Parser, parser) && !session.StoppingToken.IsCancellationRequested;

        private bool RequestColumnResize(RustPtySession session, AnsiParser parser, int cols)
        {
            bool Resize() => IsCurrentColumnResizeSource(session, parser) &&
                Avalonia.Controls.TopLevel.GetTopLevel(this) is MainWindow window &&
                window.TryResizeTerminalColumns(this, session, cols);

            if (Dispatcher.CheckAccess()) return Resize();
            if (!Monitor.IsEntered(_localSixelRecordingGate)) return false;

            // PTY delivery is serial. Yield this metrics/recorder gate while waiting so
            // layout and settings work on the dispatcher can read or update the parser.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(session.StoppingToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            bool accepted;
            Monitor.Exit(_localSixelRecordingGate);
            try
            {
                accepted = Dispatcher.InvokeAsync(Resize, DispatcherPriority.Normal, deadline.Token)
                    .GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { accepted = false; }
            finally
            {
                // Restore the caller's lock before its lexical lock scope releases it.
                Monitor.Enter(_localSixelRecordingGate); // NOSONAR S2222: ApplyOutput owns and releases this acquisition.
            }

            if (!IsCurrentColumnResizeSource(session, parser))
                throw new OperationCanceledException(session.StoppingToken);
            return accepted;
        }

        private void EchoKeyboardText(ITerminalSession session, string text)
        {
            if (session is ITerminalOutputScheduler scheduler)
                scheduler.TryScheduleOutput(() => ApplyKeyboardEcho(session, text));
            else
                ApplyKeyboardEcho(session, text);
        }

        private void ApplyKeyboardEcho(ITerminalSession session, string text)
        {
            // Use the same parser and serialization as child output. This text is display-only.
            lock (_localSixelRecordingGate)
            {
                if (!ReferenceEquals(Session, session) || Parser is not { } parser || !parser.CanEchoKeyboardText(text)) return;
                parser.Process(text);
            }
            QueueOutputUiRefresh();
        }

        // Publishing can enable the flight recorder. Output ownership must be installed first.
        private void PublishAgentSessionLifecycle(ITerminalSession session)
        {
            // Publish the PTY lifecycle to the registration (the endpoint's
            // sweep probes only this published reference, never the pane).
            if (_agentRegistration is { } agentReg)
            {
                agentReg.SetLifecycle(session);

                // Seed the first child-process sample, but OFF the UI thread:
                // ProbeHasActiveChildProcesses() is a full OS process-table scan
                // (CreateToolhelp32Snapshot on Windows, a pgrep spawn elsewhere) —
                // blocking I/O that would jank tab creation. It is thread-safe, so
                // run the probe on a background thread and post only the Sweep back
                // to the UI thread. The endpoint's 1 s sweep corrects it regardless.
                Task.Run(() =>
                {
                    var hasChildren = agentReg.ProbeHasActiveChildProcesses();
                    this.Dispatcher.Post(
                        () => agentReg.StatusMachine.Sweep(hasChildren),
                        DispatcherPriority.Background);
                });
            }
        }

        /// <summary>
        /// The non-SSH spawn: through the persistent (mux) factory when there is one, else a plain
        /// session. <paramref name="previousLost"/> is true when a mux session was started in place
        /// of one that is gone; the notice is raised once it has attached.
        /// </summary>
        /// <remarks>
        /// These notices are raised as <see cref="PersistenceNotice"/> (a window toast), never written
        /// into the buffer: the new shell's ConPTY - or the daemon's parser - owns that screen and
        /// paints its first frame over any local text.
        /// </remarks>
        private ITerminalSession? CreateLocalSession(TerminalSessionRequest request, out bool previousLost)
        {
            previousLost = false;
            if (SessionFactory is not IPersistentSessionFactory persistent)
            {
                return SessionFactory.Create(request);
            }

            return ApplyPersistentResult(request, persistent.CreatePersistent(request), out previousLost);
        }



        /// <summary>
        /// Merges global settings with this pane's profile overrides (font, theme, cursor).
        /// Shared by <see cref="ApplySettings"/> (which needs every merged field for
        /// <see cref="TermView"/>) and <see cref="CreateAndWireParser"/> (which only needs
        /// the resulting <see cref="TerminalSettings.ActiveTheme"/> colors for OSC 10/11
        /// answers), so the two call sites can never resolve the profile-effective theme
        /// differently — see the #265 wiring-bug follow-up.
        /// </summary>
        /// <summary>Hard cap on a single kitty <c>t=f</c> transport read (see <see cref="Ntilde.Mux.KittyTransportFile.MaxFileBytes"/>).</summary>
        internal const long KittyTransportMaxFileBytes = Ntilde.Mux.KittyTransportFile.MaxFileBytes;

        /// <summary>
        /// Disk reader behind <see cref="AnsiParser.ReadFileBytes"/> for kitty graphics file transport in a direct pane. The path comes from the remote byte stream, so it is
        /// treated as hostile; the rules (absolute, confined to the user's temp directory, no link out of it, size-capped, any failure a null) live in
        /// <see cref="Ntilde.Mux.KittyTransportFile"/>, which a persistent session's daemon reads with too (#887).
        /// </summary>
        internal static byte[]? ReadKittyTransportFile(string? path) => Ntilde.Mux.KittyTransportFile.Read(path);
    }
}
