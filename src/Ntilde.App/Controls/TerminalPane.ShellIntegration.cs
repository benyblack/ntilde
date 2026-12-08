using Ntilde.Mux;
using Ntilde.Pty;
using Ntilde.Shell;
using Ntilde.VT;
using Ntilde.CommandAssist.ShellIntegration.Contracts;
using Ntilde.CommandAssist.ShellIntegration.PowerShell;
using Ntilde.CommandAssist.ShellIntegration.Runtime;

namespace Ntilde.Controls
{
    /// <summary>
    /// Shell integration: the launch plan that injects it, the trackers that read its marks, and the events
    /// they raise.
    /// </summary>
    public partial class TerminalPane
    {
        /// <summary>
        /// Records that this session emitted an OSC 133 mark, and - the first time only - republishes
        /// the session context so Command Assist learns the session is instrumented.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Called from the four parser mark callbacks, i.e. on the PTY read thread. The context
        /// update itself has to happen on the UI thread (it reads <see cref="Session"/> and
        /// <c>CurrentWorkingDirectory</c> and pokes the controller), so it is posted rather than
        /// called.
        /// </para>
        /// <para>
        /// The posted update is not the only thing that closes the loop, and must not be: it lands
        /// asynchronously, so a shell whose <c>A</c>, <c>B</c> and <c>C</c> all arrive in one parse
        /// chunk could reach the capture pipeline before it. <c>AssistSessionContext</c> makes the
        /// same deduction independently from the event stream
        /// (<c>AssistSessionContext.IsShellIntegrationLive</c>). What the post is <em>necessary</em>
        /// for is durability: <c>UpdateSession</c> forgets observed markers whenever it is told
        /// integration is off, so without feeding the observation back, the next ordinary directory
        /// change would demote an instrumented remote back to markless.
        /// </para>
        /// </remarks>
        /// <summary>
        /// Whether Ntilde participates in the OSC 133 contract at all for this pane: the same switch
        /// <see cref="ApplyShellIntegrationLaunchPlan"/> and
        /// <see cref="ArmRemoteShellIntegrationTracker"/> honour, read the same way (a pane with no
        /// settings object yet is treated as enabled, which is what the arming paths do).
        /// </summary>
        /// <remarks>
        /// Consulted by the three consumption paths that hang off the raw parser callbacks rather
        /// than off the tracker - the integrated-session latch, the <c>133;C</c> payload, and the
        /// command-input window the grid read is gated on - because those callbacks are wired
        /// unconditionally and would otherwise keep consuming remote marks with the setting off. The callbacks themselves stay wired: they also feed the agent status
        /// machine and the overlay anchor, neither of which this switch governs.
        /// </remarks>
        private bool IsShellIntegrationConsumptionEnabled =>
            _settings?.CommandAssistShellIntegrationEnabled ?? true;

        private void NoteShellIntegrationMarkObserved()
        {
            if (_hasObservedShellIntegrationMark || !IsShellIntegrationConsumptionEnabled)
            {
                return;
            }

            _hasObservedShellIntegrationMark = true;
            this.Dispatcher.Post(UpdateCommandAssistContext);
        }

        private void ApplyShellIntegrationLaunchPlan(
            TerminalProfile? profile,
            ref string effectiveShell,
            ref string args,
            string startingDirectory)
        {
            if (_settings == null || !_settings.CommandAssistShellIntegrationEnabled)
            {
                return;
            }

            string shellKind = DetermineShellKind(effectiveShell);
            ShellIntegrationRegistry registry = RequireCommandAssistServices().ShellIntegrationRegistry;
            IShellIntegrationProvider? provider = registry.GetProvider(shellKind, profile?.Command);
            if (provider == null)
            {
                return;
            }

            if (!_settings.CommandAssistPowerShellIntegrationEnabled &&
                provider is PowerShellShellIntegrationProvider)
            {
                return;
            }

            ShellIntegrationLaunchPlan plan;
            try
            {
                plan = provider.CreateLaunchPlan(effectiveShell, args, startingDirectory);
            }
            catch
            {
                return;
            }

            if (!plan.IsIntegrated)
            {
                return;
            }

            effectiveShell = plan.ShellCommand;
            args = plan.ShellArguments ?? string.Empty;
            _isShellIntegrationActive = true;
            _shellIntegrationEnvOverrides = plan.EnvironmentOverrides;
            ArmShellIntegrationTracker();
        }

        /// <summary>
        /// Arms the translator that turns raw OSC 133 parser callbacks into the ordered
        /// <see cref="ShellIntegrationEvent"/> stream Command Assist consumes.
        /// </summary>
        /// <remarks>
        /// Deliberately separate from <c>_isShellIntegrationActive</c>, which the injection caller
        /// sets and which means something narrower: that <em>we</em> injected a bootstrap into this
        /// shell. Arming the translator only says the events will be delivered if they arrive - it
        /// is inert on a shell that emits no marks, since every tracker entry point is reached only
        /// from a parser mark callback. V2 Phase 2b is where a session we did not instrument arms it
        /// too; see <see cref="ArmRemoteShellIntegrationTracker"/>. Internal so a headless test can
        /// drive the real parser to tracker to dispatcher to controller path without spawning a
        /// shell.
        /// </remarks>
        internal void ArmShellIntegrationTracker()
        {
            _shellLifecycleTracker = new ShellLifecycleTracker();
            _shellLifecycleTracker.EventObserved += OnShellIntegrationEventObserved;
        }

        /// <summary>
        /// Arms the OSC 133 translator for an SSH session, so that a remote shell the user has
        /// instrumented themselves (see <c>docs/command-assist/RemoteShellIntegration.md</c>) gets
        /// the same Command Assist treatment a local integrated shell does.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Why unconditionally, before any mark has been seen.</b> The alternative - arm lazily on
        /// the first observed mark - loses that mark. <c>133;A</c> and the first <c>133;B</c> arrive
        /// with the very first remote prompt, and the <c>B</c> is what opens the command-input window
        /// the grid reader is gated on; a tracker armed after it would leave the first command line
        /// unreadable for no gain. Arming costs one object and one event subscription on a session
        /// that may never emit a mark, and produces no events until one does.
        /// </para>
        /// <para>
        /// <b>Why it cannot regress markless SSH.</b> Every path into
        /// <see cref="ShellLifecycleTracker"/> is a parser mark callback. A remote host with no
        /// snippet installed emits no OSC 133, so no event is ever dispatched, no
        /// <c>HasObservedShellIntegrationMarker</c> is set, and the heuristic Enter-time capture and
        /// the conservative markless anchoring stack behave exactly as they did before. The
        /// agent-status machinery is not affected either way: it hangs off the parser callbacks
        /// directly, never off the tracker.
        /// </para>
        /// <para>
        /// <b>Gated on the shell-integration setting</b>, which is the same switch that decides
        /// whether we inject locally. It is the user's "do not participate in the OSC 133 contract"
        /// control, and a remote host is exactly where they cannot simply uninstall the emitter.
        /// (Mark-based overlay <em>anchoring</em> is deliberately not gated on it - that path reads
        /// the parser's mark directly and predates this switch's remote meaning.)
        /// </para>
        /// <param name="profile">
        /// The profile being connected. Passed explicitly because
        /// <see cref="InitializeSessionCore"/> runs before <see cref="Profile"/> has necessarily
        /// caught up with the session being built; falls back to <see cref="Profile"/> for callers
        /// (and tests) that have already published it.
        /// </param>
        /// </remarks>
        internal void ArmRemoteShellIntegrationTracker(TerminalProfile? profile = null)
        {
            profile ??= Profile;
            if (profile?.Type != ConnectionType.SSH)
            {
                return;
            }

            if (_settings != null && !_settings.CommandAssistShellIntegrationEnabled)
            {
                return;
            }

            ArmShellIntegrationTracker();
        }

        private void OnShellIntegrationEventObserved(ShellIntegrationEvent shellEvent)
        {
            if (shellEvent.Type == ShellIntegrationEventType.CommandAccepted &&
                !string.IsNullOrWhiteSpace(shellEvent.CommandText))
            {
                _lastRelevantCommandText = shellEvent.CommandText.Trim();
            }

            // OSC 133;B (CommandStarted) used to be dropped here as a no-op: nothing consumed it,
            // and B fires once per prompt AND once per prompt repaint, so forwarding it only
            // queued dead work onto the serialized dispatcher ahead of events that did something.
            //
            // Phase 1c gave it a job. B is what opens Command Assist's command-input window
            // (AssistSessionContext.IsAcceptingCommandInput), and that window is the lifecycle gate
            // on reading the command line out of the grid: with the event dropped, the gate would
            // never open and grid-truth query state would be dead on arrival. The early-out is
            // therefore gone, and the repaint cost -- one dispatcher hop per prompt paint, doing an
            // idempotent bool set and a marker observation -- is the price of the gate.
            //
            // Faults are logged rather than dropped. This dispatch is fire-and-forget, so an exception
            // anywhere in the handler used to vanish into an unobserved Task - which is how a
            // cross-thread Avalonia write inside Command Assist initialization could break the assist
            // overlay's content with no error anywhere (the post-3a blank-overlay regression, fixed in
            // BindCommandAssistViews). One log line is the difference between that and a mystery.
            //
            // An event a restore raised belongs to the session the restore is for: dropped when the dispatcher gets to it if
            // the pane has let go of that session, so an old snapshot's directory cannot reach the new session's context.
            ITerminalSession? raisedFor = t_restoringSession;
            _ = _shellIntegrationEventDispatcher
                .EnqueueAsync(() =>
                {
                    if (raisedFor is not null && !ReferenceEquals(raisedFor, Session))
                    {
                        Interlocked.Increment(ref _restoredEventsDropped);
                        return Task.CompletedTask;
                    }

                    return HandleShellIntegrationEventAsync(shellEvent);
                })
                .ContinueWith(
                    static task => TerminalLogger.Log(
                        LogLevel.Error,
                        "Shell integration event dispatch failed: " + task.Exception),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }

        private async Task HandleShellIntegrationEventAsync(ShellIntegrationEvent shellEvent)
        {
            if (!EnsureCommandAssistInitialized())
            {
                return;
            }

            try
            {
                await _commandAssistController.HandleShellIntegrationEventAsync(shellEvent);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[TerminalPane] Shell integration event handling failed: {ex.Message}");
            }
        }

        // ── What a restore brings in step ────────────────────────────────────────
        //
        // A snapshot stands in for bytes the pane's parser never saw (all of them on an attach, the skipped stretch on a
        // resync). State that only the parser's callbacks set - the tab title, the working directory, and Command Assist's
        // knowledge that a prompt is up - therefore stayed where it was. The snapshot carries what the daemon's parser
        // knows of each, and the pane applies it right after every restore, on the delivery thread and in stream order.

        /// <summary>The directory this pane's parser last reported (OSC 7), parse thread: a snapshot's is applied when it differs.</summary>
        private string? _streamWorkingDirectory;

        /// <summary>
        /// The session a restore is applying a directory for, while it does (the delivery thread): the callback binds its
        /// UI update to it, not to whichever session the pane has by the time the callback reads <see cref="Session"/>.
        /// </summary>
        [ThreadStatic] private static ITerminalSession? t_restoringSession;

        /// <summary>
        /// The command that runs at a restore is one the pane may never have heard start: its text is not known, and its
        /// failure insight must not take the text of whatever command the pane remembers or hears next. Consumed at the
        /// next <c>D</c> (parse thread).
        /// </summary>
        private bool _restoredCommandTextUnknown;

        internal void ReconcileStreamStateForTest(MuxClientSession source, TerminalStateSnapshot snapshot) =>
            ReconcileStreamState(source, Parser!, Buffer!, snapshot);

        internal bool RestoredCommandTextUnknownForTest => _restoredCommandTextUnknown;

        /// <summary>Runs <paramref name="action"/> holding the gate a restore writes under.</summary>
        internal void HoldRestoreGateForTest(Action action)
        {
            lock (_restoreWriteGate)
            {
                action();
            }
        }
        internal string? StreamWorkingDirectoryForTest => _streamWorkingDirectory;
        internal ShellLifecycleTracker? ShellLifecycleTrackerForTest => _shellLifecycleTracker;
        internal void ResetRestoreStateForTest() => ResetRestoreState();

        /// <summary>
        /// Held by the directory callback for its session check and the writes after it, and by <see cref="ResetRestoreState"/>:
        /// a restore for a session the pane let go of finishes before the reset, or finds its session no longer the pane's.
        /// Nothing under it waits for the UI thread.
        /// </summary>
        private readonly object _restoreWriteGate = new();

        /// <summary>UI thread, with every new session: what the last stream left (tracker, directory, text) goes.</summary>
        private void ResetRestoreState()
        {
            lock (_restoreWriteGate)
            {
                _shellLifecycleTracker = null;
                _streamWorkingDirectory = null; // the next stream has reported none yet
                _restoredCommandTextUnknown = false;
                Buffer?.ClearTrackedShellMarks(); // what the last stream's snapshot installed: the next one's prompt is not that
            }
        }

        private int _restoredEventsDropped;
        internal int RestoredEventsDroppedForTest => Volatile.Read(ref _restoredEventsDropped);

        /// <summary>Tests: queues <paramref name="work"/> on the dispatcher Command Assist's events go through, to hold it.</summary>
        internal Task EnqueueShellEventBarrierForTest(Func<Task> work) => _shellIntegrationEventDispatcher.EnqueueAsync(work);

        internal void RaiseDirectoryAsRestoreForTest(ITerminalSession restoring, string cwd)
        {
            t_restoringSession = restoring;
            try { Parser!.OnWorkingDirectoryChanged?.Invoke(cwd); }
            finally { t_restoringSession = null; }
        }

        /// <summary>
        /// Parse thread, right after a snapshot was restored into this pane's buffer and parser: the tab title, the
        /// working directory, and the prompt the restored buffer shows.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>The prompt.</b> The buffer already holds what Command Assist reads at a prompt: the tracked <c>B</c> mark,
        /// re-anchored by <c>TerminalBuffer.ImportState</c>, and the command-input window it gates the grid read on
        /// (<c>AssistSessionContext.IsAcceptingCommandInput</c> is the buffer's flag). What it does not have is the
        /// <c>B</c> event: Command Assist learns that the session is instrumented, and where the prompt's anchor is, from
        /// it, and a pane that was not there for the mark never heard it. So when the restored buffer is at its input
        /// window the pane raises the parser's <c>B</c> callback once, with the mark the restore placed. That is all: the
        /// other lifecycle marks (a prompt's <c>A</c>, a command's <c>C</c> and <c>D</c>) in skipped output are not
        /// replayed, so the pane's exit code and its notion of a running command wait for the next command.
        /// </para>
        /// </remarks>
        private void ReconcileStreamState(MuxClientSession source, AnsiParser parser, TerminalBuffer buffer, TerminalStateSnapshot snapshot)
        {
            // A reconnect can replace the pane's session while this snapshot was still being restored (a session's
            // disposal does not wait for a delivery in progress): what it says is then not about what the pane shows.
            if (!IsCurrentMux(source)) return;

            // The title needs no parse-thread copy: the pane's own is UI-thread state, every title the parser raised
            // before this restore was posted before this, and every later one is posted after.
            // A snapshot from a daemon that does not say whether a title was requested (no `title_set`), with an empty title,
            // is ambiguous: the pane's title stays.
            bool? requested = snapshot.TitleRequested;
            if (snapshot.Parser?.WindowTitle is string title && (requested is not null || title.Length > 0)) // null: longer than the parser retains, so unknown here
            {
                // The pane's title is unset (null) when none was requested, and an explicitly empty one is "".
                string? target = requested == true || title.Length > 0 ? title : null;
                this.Dispatcher.Post(() =>
                {
                    if (!IsCurrentMux(source) || string.Equals(CurrentOscTitle, target, StringComparison.Ordinal)) return;
                    CurrentOscTitle = target;
                    TitleChanged?.Invoke(this, target ?? string.Empty); // an empty one clears the tab's title, as a live one does
                });
            }

            // Through the parser's own callback, so the lifecycle tracker and the UI hear it as they hear an OSC 7. Compared
            // with what the parser last reported, which is nothing after a reconnect: the snapshot's is applied then.
            //
            // Everything the restore raises is bound to the session it is for (t_restoringSession): the UI update, and the
            // events the lifecycle tracker queues for Command Assist, are dropped if the pane has let go of that session.
            lock (_restoreWriteGate)
            {
                // Rechecked under the gate the reset for a new session takes: the check and everything the restore writes
                // below are one step against it.
                if (!IsCurrentMux(source)) return;
                t_restoringSession = source;
                try
                {
                    if (snapshot.WorkingDirectory is string cwd && !string.Equals(cwd, _streamWorkingDirectory, StringComparison.Ordinal))
                    {
                        parser.OnWorkingDirectoryChanged?.Invoke(cwd);
                    }

                    RaiseRestoredPromptAndCommandState(parser, buffer);
                }
                finally
                {
                    t_restoringSession = null;
                }
            }
        }

        private void RaiseRestoredPromptAndCommandState(AnsiParser parser, TerminalBuffer buffer)
        {
            // A command that runs at the snapshot may be one the pane never heard start (its C fell in skipped output): the
            // text the pane remembers is then some earlier command's, and must not be paired with that command's output by
            // a failure insight or a long-command notice. So after every restore the text is unknown until the pane hears a
            // command start (the output mark cannot say which commands this holds for: it is dropped when its rows are
            // gone). Its end is told so; the remembered text itself stays, for a failure the pane already saw.
            _restoredCommandTextUnknown = true;

            if (buffer.IsAcceptingCommandInput && buffer.CommandStartMark is ShellIntegrationMark commandStart)
            {
                parser.OnCommandStarted?.Invoke(commandStart);
            }
        }
    }
}
