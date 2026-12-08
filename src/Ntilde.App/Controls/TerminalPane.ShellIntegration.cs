using Ntilde.Mux;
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

        // ── Stream state a restore must bring in step ────────────────────────────
        //
        // All parse thread (the mux delivery thread for a pane on a daemon), written by the parser's
        // callbacks: what this pane's own parser has seen of the stream. A snapshot restore compares
        // them with what the daemon's parser has seen (ReconcileStreamState).

        /// <summary>The last OSC 133 lifecycle mark this pane's parser raised: a <c>TerminalShellIntegrationState.Phase*</c> value.</summary>
        private int _shellPhase = TerminalShellIntegrationState.PhaseNone;

        /// <summary>
        /// How many <c>C</c> marks the session's stream has carried, as far as this pane has followed it: the daemon's
        /// count at the last restore, plus every one parsed since.
        /// </summary>
        private long _shellCommands;

        /// <summary>How many <c>D</c> marks, kept the same way: a shell may send one with no <c>C</c> before it.</summary>
        private long _shellFinishes;

        /// <summary>The directory this pane's parser last reported (OSC 7).</summary>
        private string? _streamWorkingDirectory;

        /// <summary>Set while <see cref="ReconcileShellIntegration"/> raises the mark callbacks itself.</summary>
        private ShellMarkReplay _shellMarkReplay;

        /// <summary>
        /// The command that runs now was found running by a restore: this pane never saw it accepted, so it has neither
        /// its text nor its start. Kept until its <c>D</c>, which is a real one the parser raises: that must not time
        /// the command from the restore, nor announce it as a long command the user started here.
        /// </summary>
        private bool _runningCommandIsUnseen;

        private enum ShellMarkReplay
        {
            /// <summary>The parser raised the mark: it is in the stream, at the cursor.</summary>
            None,

            /// <summary>Replayed for a command this pane saw accepted: its text and its start time are the pane's own.</summary>
            SeenCommand,

            /// <summary>Replayed for a command that started in output this pane never parsed, and is running.</summary>
            UnseenCommand,

            /// <summary>
            /// Replayed for commands that started and ended in output this pane never parsed: one cycle standing for
            /// all of them. Its two marks are raised in the same instant, so nothing may take a time from them.
            /// </summary>
            UnseenFinishedCommand,
        }

        /// <summary>A replayed mark of a command whose text and times this pane does not have.</summary>
        private bool ReplayingUnseenCommand => _shellMarkReplay is ShellMarkReplay.UnseenCommand or ShellMarkReplay.UnseenFinishedCommand;

        internal int ShellPhaseForTest => _shellPhase;
        internal ShellLifecycleTracker? ShellLifecycleTrackerForTest => _shellLifecycleTracker;

        /// <summary>
        /// What this pane had followed of a daemon session's stream when it let go of it (UI thread writes, the
        /// delivery thread takes it): a reattach to that same session goes on from there. Without it the pane would
        /// forget it saw the running command start, and that command's real end would no longer reach command history.
        /// </summary>
        private sealed record FollowedStream(Guid SessionId, int Phase, long Commands, long Finishes, bool RunningCommandIsUnseen, string? WorkingDirectory);
        private FollowedStream? _followedBeforeReset;

        /// <summary>UI thread, with every new session: the next stream starts with nothing seen.</summary>
        private void ResetStreamState()
        {
            // The session it followed: still set, or already let go of with its id kept for the reattach (a dropped
            // connection). With neither there is nothing to say whose stream this was, and what an earlier call kept stays.
            if (((Session as MuxClientSession)?.Id ?? _muxReattachId) is Guid followedId)
            {
                Volatile.Write(ref _followedBeforeReset,
                    new FollowedStream(followedId, _shellPhase, _shellCommands, _shellFinishes, _runningCommandIsUnseen, _streamWorkingDirectory));
            }

            _shellPhase = TerminalShellIntegrationState.PhaseNone;
            _shellCommands = 0;
            _shellFinishes = 0;
            _runningCommandIsUnseen = false;
            _streamWorkingDirectory = null;
        }

        /// <summary>
        /// Parse thread, right after a snapshot was restored into this pane's buffer and parser (an attach, or a resync
        /// that stands in for output the daemon did not send): brings the state that only this pane's parser callbacks
        /// set to where it would be had the pane parsed every byte up to the snapshot.
        /// </summary>
        /// <remarks>
        /// The buffer and the parser are already there (<c>TerminalStateTransfer.Restore</c>), tracked OSC 133 marks
        /// included. What is left is what the callbacks feed: the tab title, the working directory, and the command
        /// cycle that Command Assist, the agent status and the exit code follow. The daemon's parser has seen the whole
        /// stream, and its snapshot says where that left each of them.
        /// </remarks>
        private void ReconcileStreamState(MuxClientSession source, AnsiParser parser, TerminalBuffer buffer, TerminalStateSnapshot snapshot)
        {
            // A reconnect can replace the pane's session while this snapshot was still being restored (a session's
            // disposal does not wait for a delivery in progress): what it says is then not about what the pane shows.
            if (!IsCurrentMux(source)) return;

            // The same shell as before a reconnect: the stream this pane followed is the one the snapshot continues.
            if (Interlocked.Exchange(ref _followedBeforeReset, null) is { } followed && followed.SessionId == source.Id)
            {
                _shellPhase = followed.Phase;
                _shellCommands = followed.Commands;
                _shellFinishes = followed.Finishes;
                _runningCommandIsUnseen = followed.RunningCommandIsUnseen;
                _streamWorkingDirectory = followed.WorkingDirectory;
            }

            // The title needs no parse-thread copy: the pane's own is UI-thread state, every title the parser raised
            // before this restore was posted before this, and every later one is posted after.
            if (snapshot.Parser?.WindowTitle is string title) // null: longer than the parser retains, so unknown here
            {
                this.Dispatcher.Post(() =>
                {
                    if (!IsCurrentMux(source) || string.Equals(CurrentOscTitle ?? string.Empty, title, StringComparison.Ordinal)) return;
                    CurrentOscTitle = title;
                    TitleChanged?.Invoke(this, title);
                });
            }

            // Through the parser's own callback, so the lifecycle tracker and the UI hear it as they hear an OSC 7.
            if (snapshot.WorkingDirectory is string cwd && !string.Equals(cwd, _streamWorkingDirectory, StringComparison.Ordinal))
            {
                parser.OnWorkingDirectoryChanged?.Invoke(cwd);
            }

            ReconcileShellIntegration(parser, buffer, snapshot.Shell);
        }

        /// <summary>
        /// Parse thread. Raises the OSC 133 mark callbacks this pane's parser would have raised for the output it did
        /// not parse, as far as the daemon's state can say what they were, so that every consumer of those callbacks
        /// ends where a pane that parsed everything would be.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The cases, from this pane's last mark and command count against the snapshot's:
        /// </para>
        /// <list type="bullet">
        /// <item>A command the pane saw start is over: its <c>D</c> is raised, with the exit code and duration the
        /// daemon recorded when no other command has started since (it is then that command's), and with none
        /// otherwise.</item>
        /// <item>Commands that started in the skipped output and ended there are not replayed one by one: their text
        /// and times went with the output. One textless cycle stands for them, so the last exit code and the agent
        /// status are the daemon's; it never reaches the lifecycle tracker, so it patches no history entry (not with an
        /// exit code, and not with a duration measured between two marks raised in the same instant) and raises no
        /// failure insight.</item>
        /// <item>A <c>D</c> that no skipped <c>C</c> explains (a shell may send one at every prompt) is raised the same
        /// textless way, for its exit code.</item>
        /// <item>No replayed <c>D</c> is timed to now: it carries the duration the daemon has for that same command, or
        /// none.</item>
        /// <item>A command that started in the skipped output and still runs gets its <c>C</c>, without text.</item>
        /// <item>A prompt the shell has printed since gets its <c>A</c>, and at the line editor its <c>B</c> with the
        /// mark the restore placed. A <c>B</c> is raised again for an unchanged prompt too: the restore replaced
        /// every row, and the mark's coordinates with them.</item>
        /// </list>
        /// <para>
        /// The marks in the buffer are not touched here: they came with the snapshot. For the same reason no replayed
        /// <c>D</c> reads the Agent Output region: the output-region mark in the buffer is the snapshot's, which is the
        /// running command's when there is one and not the finished command's.
        /// </para>
        /// </remarks>
        private void ReconcileShellIntegration(AnsiParser parser, TerminalBuffer buffer, TerminalShellIntegrationState? shell)
        {
            // A daemon that reports no cycle (an older one, or a shell that emits no marks) leaves nothing to bring
            // in step: this pane's parser has seen no mark the daemon's has not.
            if (shell is null || shell.Phase == TerminalShellIntegrationState.PhaseNone) return;

            bool wasRunning = _shellPhase == TerminalShellIntegrationState.PhaseRunning;
            bool wasAtPrompt = _shellPhase is TerminalShellIntegrationState.PhasePrompt or TerminalShellIntegrationState.PhaseInput;
            bool running = shell.Phase == TerminalShellIntegrationState.PhaseRunning;
            long unseen = Math.Max(0, shell.Commands - _shellCommands); // C marks in output this pane did not parse
            long unseenFinishes = Math.Max(0, shell.Finishes - _shellFinishes); // D marks, which need no C before them
            long finishesBefore = _shellFinishes;

            try
            {
                // Its D is replayed only on evidence that it had one: a later command started, or the daemon holds its
                // completion. A prompt alone is none (a shell may print one with no D), and a D raised for it would
                // close the pending history entry that the real D, when it comes, is meant to complete.
                if (wasRunning && (unseen > 0 || (!running && shell.CommandFinished)))
                {
                    _shellMarkReplay = ShellMarkReplay.SeenCommand;

                    // No command since, and it has had its D: the result the daemon holds for the latest command is
                    // this command's. (Not the latest D of any kind: a shell may have sent another since.)
                    bool own = unseen == 0 && shell.CommandFinished;
                    RaiseCommandFinished(parser, own ? shell.CommandExitCode : null, own ? shell.DurationMs : null);
                }

                if (unseen - (running ? 1 : 0) > 0)
                {
                    _shellMarkReplay = ShellMarkReplay.UnseenFinishedCommand;
                    RaiseCommandAccepted(parser);
                    RaiseCommandFinished(parser, running ? null : shell.ExitCode, durationMs: null);
                }
                else if (!running && unseenFinishes > _shellFinishes - finishesBefore)
                {
                    // A D that no skipped C explains (a shell may send one at every prompt): none of the above raised
                    // it, and it is the latest completion, so its exit code is the one the pane should now hold.
                    _shellMarkReplay = ShellMarkReplay.UnseenFinishedCommand;
                    RaiseCommandFinished(parser, shell.ExitCode, durationMs: null);
                }

                _shellMarkReplay = ShellMarkReplay.UnseenCommand;
                if (running && (unseen > 0 || !wasRunning)) RaiseCommandAccepted(parser);

                _shellMarkReplay = ShellMarkReplay.SeenCommand;
                if (shell.Phase is TerminalShellIntegrationState.PhasePrompt or TerminalShellIntegrationState.PhaseInput)
                {
                    if (!wasAtPrompt || unseen > 0) parser.OnPromptReady?.Invoke();
                    if (shell.Phase == TerminalShellIntegrationState.PhaseInput && buffer.CommandStartMark is ShellIntegrationMark mark)
                    {
                        parser.OnCommandStarted?.Invoke(mark);
                    }
                }
            }
            finally
            {
                _shellMarkReplay = ShellMarkReplay.None;
            }

            _shellPhase = shell.Phase;
            _shellCommands = shell.Commands;
            _shellFinishes = shell.Finishes;

            // The import's own invalidation came before any of the above: a region that is running now, and prints
            // nothing further, would otherwise never be read into the Agent Output panel.
            _agentOutputTracker?.NotifyInvalidate();
        }

        private static void RaiseCommandAccepted(AnsiParser parser)
        {
            parser.OnCommandAccepted?.Invoke(null);
            parser.OnCommandAcceptedWithMetadata?.Invoke(null, null);
        }

        private void RaiseCommandFinished(AnsiParser parser, int? exitCode, long? durationMs)
        {
            _replayedCommandDuration = durationMs is long ms ? TimeSpan.FromMilliseconds(ms) : null;
            try
            {
                parser.OnCommandFinished?.Invoke(exitCode);
                parser.OnCommandFinishedDetailed?.Invoke(exitCode, durationMs);
            }
            finally
            {
                _replayedCommandDuration = null;
            }
        }

        /// <summary>The duration a replayed <c>D</c> carries, for the handler that is raised without one (parse thread).</summary>
        private TimeSpan? _replayedCommandDuration;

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
            _ = _shellIntegrationEventDispatcher
                .EnqueueAsync(() => HandleShellIntegrationEventAsync(shellEvent))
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
    }
}
