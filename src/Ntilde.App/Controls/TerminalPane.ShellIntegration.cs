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

        // ── Stream state a restore must bring in step ────────────────────────────
        //
        // All parse thread (the mux delivery thread for a pane on a daemon), written by the parser's callbacks: what
        // this pane's own parser has seen of the stream. A snapshot restore compares it with the daemon's list of the
        // lifecycle marks its parser has seen (ReconcileStreamState).

        /// <summary>The last OSC 133 lifecycle mark this pane's parser raised: a <c>TerminalShellIntegrationState.Phase*</c> value.</summary>
        private int _shellPhase = TerminalShellIntegrationState.PhaseNone;

        /// <summary>
        /// How many lifecycle marks (<c>A</c>, <c>B</c>, <c>C</c>, <c>D</c>) the session's stream has carried, as far as
        /// this pane has followed it: the daemon's count at the last restore, plus every one parsed since. The daemon
        /// numbers the marks it lists the same way, so the marks above this number are the ones the pane has not seen.
        /// </summary>
        private long _shellSeq;

        /// <summary>
        /// A <c>C</c> has been raised and no <c>D</c> since: a command is open, whatever prompt marks came after it (a
        /// shell may print the next prompt with no <c>D</c> before it). Which command it is, and so whether its end is
        /// the pane's to time and to put into command history, is <see cref="_runningCommandIsUnseen"/>.
        /// </summary>
        private bool _commandOpen;

        /// <summary>Which stream <see cref="_shellSeq"/> counts (the daemon's <c>Stream</c>), once a snapshot has said.</summary>
        private Guid? _shellStreamId
        {
            get => Volatile.Read(ref _shellStreamBox) is Guid id ? id : null;
            set => Volatile.Write(ref _shellStreamBox, value is Guid id ? id : null);
        }

        private object? _shellStreamBox; // the boxed id: written on the parse thread, read by the UI thread's queued work

        /// <summary>
        /// Whether work raised under the stream <paramref name="eventStream"/> belongs to a shell the pane has since left:
        /// the pane now follows another one. Work queued before the new stream's id is known (the pane has let go of the
        /// session and its snapshot has not come) is not stale: a reconnect to the same shell goes on with it.
        /// </summary>
        private bool IsStaleStream(Guid? eventStream) => eventStream is Guid raised && _shellStreamId is Guid current && raised != current;

        /// <summary>
        /// The session whose output this thread is parsing, while it is parsing (the delivery thread of a mux session, the
        /// read thread of a local one). A mark callback that finds it is no longer the pane's session is a retiring parser's
        /// late one: it must not advance the next stream's count.
        /// </summary>
        [ThreadStatic] private static ITerminalSession? t_parsingSession;

        private bool CallbackIsFromRetiredSession => t_parsingSession is { } parsing && !ReferenceEquals(Session, parsing);

        internal void ProcessAsSessionForTest(ITerminalSession session, string text)
        {
            t_parsingSession = session;
            try { Parser!.Process(text); }
            finally { t_parsingSession = null; }
        }

        /// <summary>The directory this pane's parser last reported (OSC 7).</summary>
        private string? _streamWorkingDirectory;

        /// <summary>Set while <see cref="ReconcileShellIntegration"/> raises the mark callbacks itself.</summary>
        private ShellMarkReplay _shellMarkReplay;

        /// <summary>
        /// The open command is one this pane never saw accepted: a replayed <c>C</c> raised it, so the pane has neither
        /// its text nor its start. Kept until its <c>D</c> (replayed or the parser's own), which must not time the
        /// command from the restore, nor announce it as a long command the user started here, nor reach command history.
        /// </summary>
        private bool _runningCommandIsUnseen;

        private enum ShellMarkReplay
        {
            /// <summary>The parser raised the mark: it is in the stream, at the cursor.</summary>
            None,

            /// <summary>The <c>D</c> of a command this pane saw accepted: its text and its start time are the pane's own.</summary>
            SeenCommand,

            /// <summary>
            /// A mark of a command that started in output this pane never parsed, or a <c>D</c> that no command this pane
            /// knows of explains. Nothing may take a time from it, and nothing of it reaches command history.
            /// </summary>
            UnseenCommand,
        }

        /// <summary>A replayed mark of a command whose text and times this pane does not have.</summary>
        private bool ReplayingUnseenCommand => _shellMarkReplay == ShellMarkReplay.UnseenCommand;

        internal int ShellPhaseForTest => _shellPhase;
        internal ShellLifecycleTracker? ShellLifecycleTrackerForTest => _shellLifecycleTracker;

        /// <summary>
        /// What this pane had followed of a daemon session's stream when it let go of it (UI thread writes, the
        /// delivery thread takes it): a reattach to that same session goes on from there. Without it the pane would
        /// forget it saw the running command start, and that command's real end would no longer reach command history.
        /// </summary>
        private sealed record FollowedStream(Guid SessionId, Guid? StreamId, long Sequence, bool CommandOpen, bool RunningCommandIsUnseen);
        private FollowedStream? _followedBeforeReset;

        internal void ResetStreamStateForTest() => ResetStreamState();
        internal long ShellSeqForTest => _shellSeq;

        internal void ReconcileStreamStateForTest(MuxClientSession source, TerminalStateSnapshot snapshot) =>
            ReconcileStreamState(source, Parser!, Buffer!, snapshot);

        /// <summary>
        /// Held by a restore's reconciliation for as long as it runs, and by <see cref="ResetStreamState"/>: a delivery that
        /// was still in progress when the pane let go of its session (a session's disposal does not wait for one) finishes
        /// before the reset, and one that starts after finds its session no longer the pane's. Neither writes the state of
        /// a stream it does not belong to. Nothing under it waits for the UI thread (the callbacks only post to it).
        /// </summary>
        private readonly object _streamStateGate = new();

        /// <summary>UI thread, with every new session: the next stream starts with nothing seen.</summary>
        private void ResetStreamState()
        {
            lock (_streamStateGate) ResetStreamStateCore();
        }

        private void ResetStreamStateCore()
        {
            // The session it followed: still set, or already let go of with its id kept for the reattach (a dropped
            // connection). With neither there is nothing to say whose stream this was, and what an earlier call kept stays.
            //
            // An attempt that followed nothing (an attach that failed before its snapshot, and is tried again) must not
            // replace what the attempt before it had followed.
            bool followedNothing = _shellSeq == 0 && !_commandOpen && _streamWorkingDirectory is null;
            if (((Session as MuxClientSession)?.Id ?? _muxReattachId) is Guid followedId
                && !(followedNothing && Volatile.Read(ref _followedBeforeReset)?.SessionId == followedId))
            {
                Volatile.Write(ref _followedBeforeReset,
                    new FollowedStream(followedId, _shellStreamId, _shellSeq, _commandOpen, _runningCommandIsUnseen));
            }

            _shellPhase = TerminalShellIntegrationState.PhaseNone;
            _shellSeq = 0;
            _shellStreamId = null;
            _commandOpen = false;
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
            lock (_streamStateGate)
            {
                // A reconnect can replace the pane's session while this snapshot was still being restored (a session's
                // disposal does not wait for a delivery in progress): what it says is then not about what the pane shows.
                // Checked under the gate the reset takes, so that no reset comes between this and the writes below.
                if (!IsCurrentMux(source)) return;
                ReconcileStreamStateLocked(source, parser, buffer, snapshot);
            }
        }

        private void ReconcileStreamStateLocked(MuxClientSession source, AnsiParser parser, TerminalBuffer buffer, TerminalStateSnapshot snapshot)
        {
            // The same session as before a reconnect. Whether it is the same shell (the stream this pane followed) is
            // for the marks to say: see ReconcileShellIntegration.
            FollowedStream? followed = Interlocked.Exchange(ref _followedBeforeReset, null);
            if (followed is not null && followed.SessionId != source.Id) followed = null;
            // The directory is not carried over: what the parser last reported before the pane let go may never have reached
            // the UI (its post is dropped with the stream), so the snapshot's is applied to the new stream, always.

            // The title needs no parse-thread copy: the pane's own is UI-thread state, every title the parser raised
            // before this restore was posted before this, and every later one is posted after.
            if (snapshot.Parser?.WindowTitle is string title) // null: longer than the parser retains, so unknown here
            {
                // A stream that asked for a title (even an empty one) has one, which an unset title is not: it differs from "".
                bool requested = snapshot.TitleRequested;
                this.Dispatcher.Post(() =>
                {
                    if (!IsCurrentMux(source)) return;
                    if (requested ? string.Equals(CurrentOscTitle, title, StringComparison.Ordinal) : string.Equals(CurrentOscTitle ?? string.Empty, title, StringComparison.Ordinal)) return;
                    CurrentOscTitle = title;
                    TitleChanged?.Invoke(this, title);
                });
            }

            // Which shell this snapshot is of, before anything below is queued: the directory callback's work carries it, and is
            // dropped if the pane comes to follow another shell.
            if (snapshot.Shell?.Stream is Guid snapshotStream) _shellStreamId = snapshotStream;

            // Through the parser's own callback, so the lifecycle tracker and the UI hear it as they hear an OSC 7.
            if (snapshot.WorkingDirectory is string cwd && !string.Equals(cwd, _streamWorkingDirectory, StringComparison.Ordinal))
            {
                parser.OnWorkingDirectoryChanged?.Invoke(cwd);
            }

            ReconcileShellIntegration(source, parser, buffer, snapshot.Shell, followed);
        }

        /// <summary>
        /// Parse thread. Raises the OSC 133 mark callbacks this pane's parser would have raised for the output it did
        /// not parse, so that every consumer of those callbacks ends where a pane that parsed everything would be.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The daemon lists the newest lifecycle marks its parser raised, each with its number in the stream; this pane
        /// counts the marks it parsed the same way. What it raises is exactly the listed marks above its own count, in
        /// the order the stream carried them. Nothing is inferred from a phase or a count, so a command that the pane saw
        /// start can be closed by any later restore, however many restores came between, and each <c>D</c> carries the
        /// exit code and duration its own mark carried.
        /// </para>
        /// <list type="bullet">
        /// <item>A <c>C</c> raises a start with no text, for a command this pane never saw accepted.</item>
        /// <item>The first <c>D</c> after a command the pane saw start is that command's own end: its history entry
        /// is completed, with the result the mark carried. A <c>D</c> that ends a command the pane did not see start, or
        /// that no command precedes (a shell may send one at every prompt), updates the exit code and the agent status
        /// and reaches neither command history nor the long-command notice.</item>
        /// <item>No replayed <c>D</c> is timed to now: it carries the duration its mark carried, or none.</item>
        /// <item>Of the prompt marks only the newest prompt's are raised: its <c>A</c> when the pane has not seen it,
        /// and its <c>B</c> with the mark the restore placed. A <c>B</c> is raised again for a prompt the pane did see too:
        /// the restore replaced every row, and the mark's coordinates with them.</item>
        /// <item>When the list no longer reaches back to the pane's last mark (it keeps a bounded number), a command the
        /// pane had open is closed with no result, since the mark that ended it is not there.</item>
        /// </list>
        /// <para>
        /// The marks in the buffer are not touched here: they came with the snapshot. For the same reason no replayed
        /// <c>D</c> reads the Agent Output region: the output-region mark in the buffer is the snapshot's, which is the
        /// running command's when there is one and not the finished command's.
        /// </para>
        /// </remarks>
        private void ReconcileShellIntegration(MuxClientSession source, AnsiParser parser, TerminalBuffer buffer, TerminalShellIntegrationState? shell, FollowedStream? followed = null)
        {
            // A command the pane followed in another shell (a daemon restart started a fresh one under this session id) is over:
            // the agent status must not go on reporting it, whatever the new shell has sent.
            if (followed is { CommandOpen: true, StreamId: { } before } && shell?.Stream is Guid after && before != after)
            {
                _agentRegistration?.StatusMachine.NotifyCommandFinishedUntimed(exitCode: null, duration: null);
            }

            // Which shell this stream is, as soon as the daemon says (before it has sent a mark too).
            if (shell?.Stream is Guid stream) _shellStreamId = stream;

            // A daemon that reports no marks (an older one, or a shell that emits none) leaves nothing to bring in step:
            // this pane's parser has seen no mark the daemon's has not.
            if (shell?.Marks is not { Count: > 0 } marks) return;

            // What a reconnect let go of is this stream's only when both name the same shell: a session id can outlive its
            // shell (a daemon restart starts a fresh one under the saved id), and a count only ever grows. A pane that never
            // learned its stream's id has no count it can vouch for, and starts from nothing.
            if (followed is { StreamId: { } followedStream } && followedStream == shell.Stream && shell.Sequence >= followed.Sequence)
            {
                _shellSeq = followed.Sequence;
                _commandOpen = followed.CommandOpen;
                _runningCommandIsUnseen = followed.RunningCommandIsUnseen;
            }

            long seen = _shellSeq;
            int latest = marks[^1].Kind;
            bool acceptedRaised = false;

            try
            {
                // The list does not reach back to where this pane left off: a command it had open has had its end
                // in the part that is gone, and which result was that command's is not known.
                if (shell.LostThrough > seen && _commandOpen)
                {
                    _shellMarkReplay = _runningCommandIsUnseen ? ShellMarkReplay.UnseenCommand : ShellMarkReplay.SeenCommand;
                    RaiseCommandFinished(parser, exitCode: null, durationMs: null);
                }

                // Everything up to the newest prompt's own marks: only the commands matter. (The marks of earlier prompts
                // do not: nothing this pane shows of them is still there to be set.)
                int tail = marks.Count;
                while (tail > 0 && marks[tail - 1].Kind is TerminalShellIntegrationState.PhasePrompt or TerminalShellIntegrationState.PhaseInput) tail--;

                for (int i = 0; i < tail; i++)
                {
                    TerminalShellLifecycleMark mark = marks[i];
                    if (mark.Sequence <= seen) continue;

                    if (mark.Kind == TerminalShellIntegrationState.PhaseRunning)
                    {
                        _shellMarkReplay = ShellMarkReplay.UnseenCommand;
                        RaiseCommandAccepted(parser);
                        acceptedRaised = true;
                    }
                    else if (mark.Kind == TerminalShellIntegrationState.PhaseFinished)
                    {
                        // The first D after a C this pane saw is that command's own end. Any other has no command this
                        // pane knows of behind it: a command it never saw accepted, or none at all.
                        _shellMarkReplay = _commandOpen && !_runningCommandIsUnseen ? ShellMarkReplay.SeenCommand : ShellMarkReplay.UnseenCommand;
                        RaiseCommandFinished(parser, mark.ExitCode, mark.DurationMs);
                    }
                }

                // The newest prompt: one the pane has seen printed again needs only its mark.
                _shellMarkReplay = ShellMarkReplay.None;
                for (int i = tail; i < marks.Count; i++)
                {
                    TerminalShellLifecycleMark mark = marks[i];
                    if (mark.Kind == TerminalShellIntegrationState.PhasePrompt)
                    {
                        if (mark.Sequence > seen) parser.OnPromptReady?.Invoke();
                    }
                    else if (buffer.CommandStartMark is ShellIntegrationMark commandStart)
                    {
                        parser.OnCommandStarted?.Invoke(commandStart);
                    }
                }
            }
            finally
            {
                _shellMarkReplay = ShellMarkReplay.None;
            }

            _shellPhase = latest;
            _shellSeq = shell.Sequence;
            _shellStreamId = shell.Stream;

            // A command the pane saw start and that is still open (running, or with the next prompt already printed and no
            // D yet) was not raised again, and a reconnect has reset the Agent Output tracker: it must go on reading that
            // command's region, which the snapshot placed. A tracker that already follows it keeps the read it has pending.
            if (_commandOpen && !acceptedRaised) _agentOutputTracker?.NotifyCommandResumed();

            // What the pane shows as the last exit code is the daemon's, whatever the marks above set on the way (and
            // whatever a reconnect cleared before the snapshot came).
            int? lastExitCode = shell.ExitCode;
            Guid? restoredStream = shell.Stream;
            this.Dispatcher.Post(() =>
            {
                // Not after the pane let go of this session, nor once it follows another shell: a reconnect clears the code,
                // and the next stream sets its own.
                if (IsCurrentMux(source) && !IsStaleStream(restoredStream)) LastExitCode = lastExitCode;
            });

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
            _replayedCommandDuration = DurationOf(durationMs);
            if (_replayedCommandDuration is null) durationMs = null; // every consumer gets the same answer, and none a value it cannot hold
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

        /// <summary>
        /// A duration a <c>D</c> reported, as a time span; none when it is not one (the parser reads any number the shell
        /// wrote, and a value that does not fit a <see cref="TimeSpan"/> must not stop the marks after it).
        /// </summary>
        private static TimeSpan? DurationOf(long? milliseconds) =>
            milliseconds is long ms && ms >= 0 && ms <= TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond ? TimeSpan.FromMilliseconds(ms) : null;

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
            //
            // Fenced by stream: raised on the parse thread, under the stream it belongs to, and dropped when the dispatcher
            // gets to it if the pane follows another shell by then: an old shell's completion must not patch the new
            // shell's pending history entry. (A reconnect to the same shell keeps it: the pane has already counted its mark.)
            Guid? eventStream = _shellStreamId;
            _ = _shellIntegrationEventDispatcher
                .EnqueueAsync(() =>
                {
                    if (IsStaleStream(eventStream))
                    {
                        Interlocked.Increment(ref _staleShellEventsDropped);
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

        private int _staleShellEventsDropped;
        internal int StaleShellEventsDroppedForTest => Volatile.Read(ref _staleShellEventsDropped);

        /// <summary>Tests: queues <paramref name="work"/> on the dispatcher Command Assist's events go through, to hold it.</summary>
        internal Task EnqueueShellEventBarrierForTest(Func<Task> work) => _shellIntegrationEventDispatcher.EnqueueAsync(work);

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
