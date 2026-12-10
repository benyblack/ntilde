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

            // The B a restore raises is for the session the restore is for, so what it observed is kept with that session's
            // state, not in the pane-wide latch a reconnect resets and a new session would then be read through: a restore a
            // reconnect overtook (between its reading the prompt and raising this) finds the state is not the pane's and
            // writes nothing, and a state that is the pane's is read as the latch is.
            ITerminalSession? raisedFor = t_restoringSession;
            if (raisedFor is not null)
            {
                if (StreamFor(raisedFor) is not { } stream || stream.ShellIntegrationObserved)
                {
                    return;
                }

                stream.ShellIntegrationObserved = true;
                this.Dispatcher.Post(() =>
                {
                    if (!ReferenceEquals(raisedFor, Session)) return;
                    UpdateCommandAssistContext();
                });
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
        //
        // No lock is held across any of it. A restore is bound to the session it is for by identity: the state it writes
        // (StreamState) belongs to one session, and a restore of a session the pane has let go of finds the state is not its
        // own and writes nothing. Locks were tried first (a gate shared by the restore, the directory callback and the pane's
        // reset for a new session); one held across the import waits for the buffer's write lock, which an earlier
        // connection's delivery holds while its own directory callback waits for the gate.

        /// <summary>
        /// What this pane keeps of the stream of one session between restores: written by that session's delivery thread
        /// (its restores and its parse, which are the same thread), read by it, and never shared with another session's.
        /// </summary>
        private sealed class StreamState(ITerminalSession session)
        {
            internal ITerminalSession Session { get; } = session;

            /// <summary>The directory this pane's parser last reported (OSC 7): a snapshot's is applied when it differs.</summary>
            internal string? WorkingDirectory;

            /// <summary>
            /// Set by a restore that leaves a command running (<c>TerminalStateSnapshot.CommandRunning</c>): the pane
            /// may never have heard it start, so its text is not the one the pane remembers, and its failure insight and
            /// long-command notice are told so. Cleared by the command's own <c>D</c>, by a prompt the stream itself starts
            /// (a <c>B</c>: no command runs there, whatever became of the <c>D</c>), and by a snapshot that says none runs.
            /// </summary>
            internal bool CommandTextUnknown;

            /// <summary>Set by the <c>B</c> a restore raised for this session: Command Assist learns that the session is instrumented.</summary>
            internal volatile bool ShellIntegrationObserved;
        }

        private StreamState? _stream;

        /// <summary>
        /// The state of <paramref name="session"/>'s stream, begun the first time the pane's own session asks for it; null
        /// when <paramref name="session"/> is not the pane's (it was let go of: what it would write is nobody's). The
        /// pane's reset for a new session needs to do nothing: the new session's state is a different object.
        /// </summary>
        private StreamState? StreamFor(ITerminalSession? session)
        {
            if (session is null) return null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                _streamLookupHookForTest?.Invoke();
                StreamState? current = Volatile.Read(ref _stream);

                // Whether the session is the pane's is asked after the state was read, never before: a caller that was held
                // between the two would otherwise find its successor's state, take it for something to replace, and publish
                // its own over it. Not the pane's: nobody's, whether or not its state is still cached (a delayed restore of a
                // session the pane let go of would otherwise write its directory to what the new session shares with it).
                // A session the pane switches to after this is asked has not published yet, or publishes after this read and
                // makes the exchange below fail.
                if (!ReferenceEquals(session, Session)) return null;
                if (current is not null && ReferenceEquals(current.Session, session)) return current;
                var begun = new StreamState(session);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _stream, begun, current), current)) return begun;
            }

            return null;
        }

        /// <summary>
        /// The session a restore is applying state for, while it does (the delivery thread): the directory callback and the
        /// events the lifecycle tracker queues bind to it, not to whichever session the pane has by the time they read
        /// <see cref="Session"/>.
        /// </summary>
        [ThreadStatic] private static ITerminalSession? t_restoringSession;

        internal void ReconcileStreamStateForTest(MuxClientSession source, TerminalStateSnapshot snapshot) =>
            ReconcileStreamState(source, Parser!, Buffer!, snapshot);

        /// <summary>Tests: runs at the top of every attempt to find a session's state, to hold a caller where a switch can overtake it.</summary>
        private Action? _streamLookupHookForTest;
        internal void SetStreamLookupHookForTest(Action? hook) => _streamLookupHookForTest = hook;

        /// <summary>Tests: runs in the directory callback after its session's state was found, before the tracker is written.</summary>
        private Action? _directoryCallbackHookForTest;
        internal void SetDirectoryCallbackHookForTest(Action? hook) => _directoryCallbackHookForTest = hook;

        internal void SetSessionForTest(ITerminalSession? session) => Session = session;
        internal object? StreamForTest(ITerminalSession session) => StreamFor(session);
        internal void ArmShellIntegrationTrackerForTest(ShellLifecycleTracker tracker) => _shellLifecycleTracker = tracker;

        internal bool RestoredCommandTextUnknownForTest => StreamFor(Session)?.CommandTextUnknown ?? false;
        internal string? StreamWorkingDirectoryForTest => StreamFor(Session)?.WorkingDirectory;
        internal ShellLifecycleTracker? ShellLifecycleTrackerForTest => _shellLifecycleTracker;

        private int _restoredEventsDropped;
        internal int RestoredEventsDroppedForTest => Volatile.Read(ref _restoredEventsDropped);

        /// <summary>Tests: queues <paramref name="work"/> on the dispatcher Command Assist's events go through, to hold it.</summary>
        internal Task EnqueueShellEventBarrierForTest(Func<Task> work) => _shellIntegrationEventDispatcher.EnqueueAsync(work);

        /// <summary>Tests: the latch as Command Assist reads it, the pane's own or the one a restore left for the pane's session.</summary>
        internal bool ShellIntegrationObservedForTest => _hasObservedShellIntegrationMark || ObservedByRestoreForCurrentSession();

        private bool ObservedByRestoreForCurrentSession() =>
            Session is { } current && StreamFor(current)?.ShellIntegrationObserved == true;

        internal void RaiseCommandStartedAsRestoreForTest(ITerminalSession restoring, ShellIntegrationMark mark)
        {
            t_restoringSession = restoring;
            try { Parser!.OnCommandStarted?.Invoke(mark); }
            finally { t_restoringSession = null; }
        }

        internal void RaiseDirectoryAsRestoreForTest(ITerminalSession restoring, string cwd)
        {
            t_restoringSession = restoring;
            try { Parser!.OnWorkingDirectoryChanged?.Invoke(cwd); }
            finally { t_restoringSession = null; }
        }

        /// <summary>
        /// Parse thread, right after a snapshot was restored into this pane's buffer and parser: the working directory,
        /// and the prompt the restored buffer shows. (The title is <see cref="ApplyRestoredTitle"/>.)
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
            // The pane's session may have been replaced while this snapshot was being restored (a session's disposal does
            // not wait for a delivery in progress): what it says is then not about what the pane shows, and its state is
            // not this pane's to write.
            if (StreamFor(source) is not { } stream) return;

            // Through the parser's own callback, so the lifecycle tracker and the UI hear it as they hear an OSC 7. Compared
            // with what the parser last reported, which is nothing after a reconnect: the snapshot's is applied then.
            //
            // Everything the restore raises is bound to the session it is for (t_restoringSession): the UI update, and the
            // events the lifecycle tracker queues for Command Assist, are dropped if the pane has let go of that session.
            t_restoringSession = source;
            try
            {
                if (snapshot.WorkingDirectory is string cwd && !string.Equals(cwd, stream.WorkingDirectory, StringComparison.Ordinal))
                {
                    parser.OnWorkingDirectoryChanged?.Invoke(cwd);
                }

                RaiseRestoredPromptAndCommandState(stream, parser, buffer, snapshot);
            }
            finally
            {
                t_restoringSession = null;
            }
        }

        private static void RaiseRestoredPromptAndCommandState(StreamState stream, AnsiParser parser, TerminalBuffer buffer, TerminalStateSnapshot snapshot)
        {
            // A command that runs at the snapshot may be one the pane never heard start, its C having fallen in skipped
            // output: the text the pane remembers is then some earlier command's, and must not be paired with that command's
            // output by a failure insight or a long-command notice. Its end is told so, and the remembered text itself
            // stays, for a failure the pane already saw. The daemon says whether one runs (a closed input window does not:
            // it is also what a session has before its first prompt and between a D and the next B).
            // A snapshot that does not say (an older daemon, or one that shed it to fit the frame) leaves what the pane knows.
            if (snapshot.CommandRunning is bool running) stream.CommandTextUnknown = running;

            if (buffer.IsAcceptingCommandInput && buffer.CommandStartMark is ShellIntegrationMark commandStart)
            {
                parser.OnCommandStarted?.Invoke(commandStart);
            }
        }
    }
}
