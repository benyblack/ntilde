# ntilde multiplexer — Phase 1: `Ntilde.Mux` core (in-process, no daemon)

**Status:** approved task, design below. **Branch:** `feat/mux-phase1-core` off `origin/dev-mux`,
PR targets `dev-mux`. **Predecessor:** Phase 0 (PR #472, `docs/superpowers/specs/2026-09-22-ntilde-mux-phase0.md`).
**Closes:** #473.

## 1. Goal

Build the multiplexer core as a library, exercised entirely in-process over in-memory streams. The
mux owns a real `ITerminalSession` plus the authoritative headless `AnsiParser` + `TerminalBuffer`;
clients attach, receive a snapshot tagged with a stream position, then every later output chunk and
resize as ordered stream events, and keep their own parser+buffer equal to the mux's.

Phase 2 hosts `MuxServer` in `ntilde mux serve` and attaches `TerminalPane` through
`MuxClientSession`. Everything here is shaped so that Phase 2 is wiring: a listener that yields
`Stream`s, and a session type that already implements `ITerminalSession`.

### Non-goals (Phase 1)

No daemon process, no sockets or named pipes, no endpoint discovery, no GUI wiring, no
`TerminalSettings` fields, no user-visible behaviour change. SSH sessions are not spawnable through
the mux (see §9).

## 2. Assemblies

| Assembly | References | Role |
|---|---|---|
| `Ntilde.Mux.Contracts` (new) | none (leaf) | Wire protocol: framing, frame kinds, binary payload codecs, JSON DTOs + source-generated context, error codes, version negotiation. |
| `Ntilde.Mux` (new) | Pty, VT, Replay, Mux.Contracts | `HeadlessTerminalSession`, `MuxServer`, `MuxClient`, `MuxClientSession`, in-memory transport. `IsAotCompatible=true`. |

Both new libraries set `IsAotCompatible=true` and `TreatWarningsAsErrors=true`, which turns the
trim/AOT analyzer warnings (`IL2026`, `IL3050`, …) into build errors for them regardless of whether
anything publishes them yet. `Ntilde.Pty` still does not reference `Ntilde.VT`: the headless session
lives in `Ntilde.Mux`.

## 3. Raw byte tap (`Ntilde.Pty`, `Ntilde.Platform`)

`ITerminalByteOutput { event Action<ReadOnlyMemory<byte>>? OnRawOutputReceived; }` is an optional
interface next to `ITerminalSessionCapabilities`. Every chunk handed to a handler is a **fresh array
the receiver owns**. The shared implementation is `RawOutputTap` (Pty, public so `Ntilde.Platform`
can use it):

- `Publish(ReadOnlySpan<byte>)` runs on the session's producer thread (RustPtySession: the read
  loop, immediately after `RecordChunk`; NativeSshSession: the poll loop, immediately after
  `RecordChunk`). Same order as the recorders and as the string event.
- **First-subscriber replay, like the string path.** Chunks published before the first raw
  subscriber are retained and replayed to it, because `RustPtySession` starts reading in its
  constructor and the mux can only subscribe after the factory returns.
- **Retention ends when anyone subscribes to the string event first.** A normal GUI session's pane
  subscribes to `OnOutputReceived` immediately, which drops the retained raw chunks and stops
  retention for good. Result: when nobody taps the bytes, the read loop allocates nothing new
  after startup.
- A throwing raw handler is contained and logged. It must not end the read loop the way an escape
  into `ReadLoop`'s catch-all would.
- `OpenSshSession`/`SshSession` forward the event to their inner session when it implements the
  interface. `NativeSshSession` also publishes its synthetic diagnostic text (warnings, failure
  banners) as UTF-8, so the raw stream carries everything the string stream does.

This closes the Phase 0 follow-up "expose stream position from `ITerminalSession`": the mux runs its
own `Utf8ChunkDecoder` over the tapped bytes, so its `ConsumedBytes`/`PendingTail` are the stream
position.

## 4. The model

- **Stream offset** (`rawOffset`): total raw bytes the mux has fed its decoder. `Output.seq` is the
  offset *before* that chunk; `ResizeEvent.seq` is the offset at which the resize applies.
- **Snapshot position:** `StreamSeq = decoder.ConsumedBytes` and `DecoderTail = decoder.PendingTail`,
  so `StreamSeq + DecoderTail.Length == rawOffset` at capture. `Attached.seq == StreamSeq`.
- **Client continuity check:** after a snapshot the client expects the next frame at
  `StreamSeq + DecoderTail.Length`. Each `Output` must start exactly where the previous one ended,
  and each `ResizeEvent` at the current offset. Any gap or overlap is a protocol error and the
  connection is dropped. It is never healed silently.
- **Device queries:** only the mux parser writes `OnResponse` to the session. `MuxClientSession`
  reports `AnswersDeviceQueries = true`, which Phase 0 already wired to suppress a pane's replies
  and its in-band resize reports.
- **Size policy:** latest resize wins. Attaching also counts as a resize, to the attaching client's
  presentation size.
- **Presentation** (`cols, rows, cellWidthPx, cellHeightPx, defaultFg, defaultBg,
  kittyKeyboardEnabled`) from the latest attach or resize request is applied to the mux parser
  (`CellWidth`, `CellHeight`, `DefaultForeground`, `DefaultBackground`, `KittyKeyboardEnabled`) so
  that `CSI 14 t`, `CSI 16 t`, OSC 10/11 and `CSI ? u` answers describe the client the user is
  looking at.

## 5. Threading

| Thread | Owner | Does |
|---|---|---|
| `PtyRead-*` (existing) | RustPtySession | `pty_read`, recorders, **tap publish** → enqueue into the session's bounded data queue (blocks when full = back-pressure to the PTY, same as today's string queue). |
| `MuxParse-{id}` | HeadlessTerminalSession | The **only** thread that touches the mux parser/buffer. Drains two queues with `BlockingCollection.TakeFromAny(control, data)`: control items (resize, presentation, attach, detach, invoke) take priority and run *between* `Process()` calls; data items (chunks, exit, flush barriers) run in arrival order. After parsing a chunk it builds one pooled `Output` frame and offers it to every attached client (skipped entirely when none is attached). |
| `MuxAccept` | MuxServer | Blocks in `IMuxListener.Accept`. |
| `MuxConnRead-{id}` / `MuxConnSend-{id}` | per server connection | Reader parses frames and dispatches requests (never captures snapshots, it posts them to the parse thread). Sender drains a bounded, byte-budgeted queue into the stream. |
| `MuxClientRead` / `MuxClientSend` | MuxClient | The reader is the **delivery thread**: it raises `SnapshotReceived`, `OnOutputReceived`, `StreamResize`, `OnExit` for all sessions on that connection, strictly in frame order. The sender drains a bounded frame queue. |

No thread-pool work on the output path. Snapshot capture runs on the parse thread (buffer read lock,
~27 ms for 10k rows per Phase 0), never on a client reader thread.

**Resize on the parse thread:** apply presentation → `buffer.Resize(cols, rows)` → broadcast
`ResizeEvent{seq = rawOffset}` → `session.Resize(cols, rows)` → if mode 2048 is on,
`parser.SendInBandResize`. Bytes the child writes after learning the new size therefore sort after
the event. A resize to the current size is a no-op and emits no event.

**Attach on the parse thread (atomic with respect to the stream):** apply presentation and resize
(broadcast to the other clients) → capture → serialize → size check → enqueue the `Snapshot` frame
to this client → subscribe it. If the session has exited, an `Exited` notification follows. Every
later chunk reaches this client after its snapshot, and no chunk reaches it twice. A **re-attach**
keeps the client's existing subscription until the new snapshot is enqueued, so a refused re-attach
(for example `snapshot_too_large` once the scrollback has grown) leaves the working stream intact.
Until then the client is an ordinary subscriber, so it also receives that attach's `ResizeEvent`,
followed by the snapshot that supersedes it.

## 6. Wire protocol (`Ntilde.Mux.Contracts`)

Frame = `u8 kind`, `u32 payloadLength` (little-endian), payload. `MaxFrameBytes = 64 MiB` of payload.
A header announcing more is refused with `frame_too_large` before any payload is read.

| Kind | Byte | Payload |
|---|---|---|
| `Request` | 0x01 | JSON `MuxRequest { id, method, params }`. `id == 0` means no response wanted (used for `resize`). |
| `Response` | 0x02 | JSON `MuxResponse { id, result? , error? }`. `id == 0` with an error is connection-level, sent right before the server closes. |
| `Notification` | 0x03 | JSON `MuxNotification { method, params }`. |
| `Input` | 0x10 | `sessionId[16]` + UTF-8 bytes of one `SendInput` string. |
| `Output` | 0x11 | `sessionId[16]` + `seq i64` + raw bytes. |
| `ResizeEvent` | 0x12 | `sessionId[16]` + `seq i64` + `cols i32` + `rows i32`. |
| `Snapshot` | 0x13 | `requestId i64` + `sessionId[16]` + `seq i64` + snapshot JSON (`TerminalStateSerializer`). This is `Attached`. |

Integers are little-endian. Guids are `Guid.TryWriteBytes` layout.

Methods (task-text name → shipped shape):

| Task text | Method / frame | Params → result |
|---|---|---|
| `Hello` → `Welcome` | `hello` | `{minVersion,maxVersion,clientKind}` → `{version,forceConPtyFiltering}` |
| `ListSessions` → `SessionList` | `listSessions` | `{}` → `{sessions:[{sessionId,title,command,arguments,cols,rows,running,exitCode,attachedClients,faulted}]}` |
| `Spawn` → `Spawned` | `spawn` | `{command,arguments,startingDirectory,cols,rows,environmentOverrides,skipPowerShellPostLaunchInit,title}` → `{sessionId}` |
| `Attach` → `Attached` | `attach` | `{sessionId,maxScrollbackRows,presentation}` → **`Snapshot` frame** (or an error `Response`) |
| `Detach`, `Kill` | `detach`, `kill` | `{sessionId}` → `{}`. `detach` also takes an optional, additive `attachRequestId`: set when the client undoes one specific attach (it gave up on it, or refused its snapshot as too large), and the server ignores the detach if this connection has since posted a newer attach for that session to the session, so a late snapshot's cleanup never removes a retry's subscription. Without it, detach is unconditional. |
| `Input` | `Input` frame | — |
| `Output` | `Output` frame | — |
| `ResizeRequest` | `resize` (id 0) | `{sessionId,cols,rows,presentation?}` |
| `ResizeEvent` | `ResizeEvent` frame | — |
| `Exited` | notification `exited` | `{sessionId,exitCode}` |
| *(added)* | notification `faulted` | `{sessionId,message?}`: the session's headless parser failed. It is the last frame for that session: the server drops every subscriber (and refuses later attaches) instead of letting the offset move on under them, which a client could only read as a gap. The client raises `MuxClientSession.Faulted`, detaches locally, and keeps the connection. Additive: an older client ignores it and sees the stream stop. |
| *(added 2026-12-04)* | **`Snapshot` frame**, request id 0 | A resync (§7): replaces an attached session's state and stream position as an attach's snapshot does. Sent only to a client whose `hello` carried `resync: true`; a client that did not offer it reads one as unsolicited (`protocol_error`). The stream offset never moves back. An older daemon ignores the hello member and never sends one. |
| `SessionInfo` | `sessionInfo` | `{sessionId}` → `{running,exitCode,hasActiveChildProcesses,pid}` |
| `StartRecording`, `StopRecording` | `startRecording`, `stopRecording` | `{sessionId,path}` / `{sessionId}` → `{}` |
| `EnableFlightRecording`, `DisableFlightRecording` | same names | `{sessionId,maxBytes}` / `{sessionId}` → `{}` |
| `ExportFlight` | `exportFlight` | `{sessionId}` → `{exported,bytes,eventCount,firstEventMs,lastEventMs,truncatedAtStart}` |
| `Ping`/`Pong` | `ping` | `{}` → `{}` |

**Version negotiation:** `chosen = min(serverMax, clientMax)`, accepted if
`chosen >= max(serverMin, clientMin)`. Otherwise `version_mismatch`, and the server closes. The client
also rejects a `Welcome` outside its own range.

**Error codes:** `version_mismatch`, `unknown_session`, `session_exited`, `frame_too_large`,
`snapshot_too_large`, `client_too_slow`, plus `protocol_error`, `spawn_failed`, `internal_error`.

**Untrusted input:** every frame header is validated before its payload is read, every JSON payload
goes through the source-generated context (and a `required` member that is missing is a
`JsonException`), and binary payloads are length-checked before they are sliced. Malformed JSON,
an unknown frame kind, or a frame the peer may not send (for example `Output` from a client) closes
the connection with `protocol_error`, and nothing reaches a buffer.

## 7. Resource policy (closes #473)

- **Server:** `maxScrollbackRows` is clamped to `MuxServerOptions.MaxAttachScrollbackRows` (default
  20 000). A serialized snapshot larger than `MaxSnapshotBytes` (default `MaxFrameBytes` minus the
  32-byte snapshot header) is refused with `snapshot_too_large`. Every peer-supplied geometry
  (`spawn`, an attach's presentation, `resize` and its presentation) must fit
  `MuxServerOptions.MaxDimension` (default 10 000 per dimension) and `MaxCells` (default 1 000 000,
  the client's default ceiling): anything over is a `protocol_error` request error, the connection
  stays open, and the geometry never reaches a buffer or a `ResizeEvent`. A factory-created child
  that the server then fails to wrap is disposed and reported as `spawn_failed`.
- **Client:** `MuxAttachLimits { MaxSnapshotBytes, MaxCells (cols×rows), MaxScrollbackRows }`
  (defaults 64 MiB, 1 000 000, 50 000). The byte ceiling is checked before deserialization, and the
  cell and scrollback ceilings are checked after deserialization but before `SnapshotReceived` is
  raised. `SnapshotReceived` is the only path to `TerminalStateTransfer.Restore`, so no oversized
  snapshot can reach a buffer. A refused attach tells the server to detach.
- **Send budget:** each server connection has a stream byte budget (`ClientSendBudgetBytes`,
  default 16 MiB) that governs Output, ResizeEvent and control frames (responses, notifications).
  Snapshot frames are not charged to it: they share the connection's one FIFO queue (so ordering is
  unchanged) but are accounted separately against `MaxQueuedSnapshotBytes` (default 256 MiB), a
  sanity bound on snapshot bytes queued or in flight. Each account accepts any frame while it is
  empty and otherwise only a frame that fits what is left, so a single snapshot larger than either
  limit still goes out, and parallel attaches on one GUI connection while other sessions' output is
  queued never read as a slow client. Overflowing either account disconnects that client
  immediately as `client_too_slow`, and the parse thread and the other clients never wait.
- **Resync instead of a drop (added 2026-12-04):** a client whose `hello` offered `resync` is not
  disconnected for falling behind on output. A window parses the same bytes as its local daemon and can
  be the slower of the two: measured on macOS, a 500 MB `cat` put the window 16 MiB behind after about
  4 s, the daemon dropped the connection, and every pane on it stopped at "[Multiplexer disconnected]".
  For such a client, Output frames have an account of their own (same limit, `ClientSendBudgetBytes`),
  so the stream account holds only ResizeEvent and control frames and a reply never overflows because
  output is queued. When a session's Output frame does not fit (and the session already has output
  queued on that connection: a session with none queued, or with less than a sixteenth of the budget,
  is always taken while the account stays within twice the budget, so a quiet pane does not pay for
  a flooding neighbour), the frame is not sent and that subscriber **lags**: it stays attached, and gets
  no Output, FileTransfer or ResizeEvent frame for the session, since each sits at a stream offset it
  will not reach. Once the connection has written every frame it had queued at that moment, the
  session sends a snapshot of its state now (the scrollback rows and size limit of the subscriber's
  attach; no resize, no change of subscription) in a `Snapshot` frame with request id 0, and output
  flows again from that offset. The skipped output is not sent: the headless buffer already holds what
  it amounted to. The child's exit resyncs a lagging subscriber at once, ahead of `exited`, so it ends
  on the final screen. The wait is what paces it: a client that reads nothing costs the session
  nothing, and one that reads slowly gets at most one snapshot per drained backlog. A resync snapshot
  that cannot be built or is over the attach's size limit ends the client as `client_too_slow`, as
  before. One that only finds no room beside other queued snapshots (several panes of one window
  catching up together) is not sent: the subscriber goes on lagging and a new snapshot is taken once
  the queue has been written; an `exited` it missed meanwhile follows that snapshot. Resync snapshots
  are charged to an account of their own (bound `MaxQueuedSnapshotBytes`), never to the snapshot
  account, so bringing one pane back in step cannot take the room an attach's snapshot or a
  `readScreen` reply needs. A resync always carries parser state: a client reads one without it as a
  `protocol_error`. A window that cannot restore a resync lets go of that session (a detach; the
  shell keeps running) and shows the disconnected banner, since the stream goes on from a position its
  buffer is not at. **A lagging client that stops reading is still dropped:** when a session waits to
  resynchronise a subscriber and the connection has taken no bytes for `LaggingClientStallTimeout`
  (2 min, seen past that time by two of the daemon's ticks in a row; progress is counted in 64 KiB
  write slices, the finest a stream reports), the client is disconnected as `client_too_slow`,
  so it cannot keep an exited session from being reaped. A reader that is slow but advancing is not
  affected (writes are sliced, so a large frame on a slow link shows progress). The wait runs from
  the refused frame until the resync snapshot that answers it is written, and is timed from its own
  start, not from an idle connection's last write. The snapshot takes the place of the catch-up
  entry it answers, including when the child's exit resynchronises a subscriber before that
  entry's callback has come, so the wait is one wait and is not timed anew from the exit. A FileTransfer frame that does not fit the snapshot
  account makes such a subscriber lag in the same way, where it disconnects any other client. A
  restore in the window clears a selection made on the rows it replaced; the selection is tied to
  the buffer contents it was made on (`TerminalBuffer.ContentEpoch`, changed under the write lock by
  every state import, and by the resize a restore makes to the snapshot's geometry before it imports), and a copy compares that under the read lock, so one that runs before the
  clear copies nothing instead of reading the old coordinates out of the new rows. The epoch identifies an
  import within one buffer, so the view clears its selection, and ends a drag in progress, when it is given another buffer (a reconnect that
  changes the SIXEL policy), and a frame is drawn from a copy of the selection, so the epoch it is checked
  against and the coordinates it draws are one moment's.
  **What a restore brings in step (added 2026-12-07).** A pane's parser callbacks set state the
  buffer does not hold: the tab title, the working directory, and Command Assist's knowledge that a
  prompt is up. A snapshot stands in for bytes the pane's parser never saw (all of them on an attach,
  the skipped stretch on a resync), so it carries what the daemon's parser knows of each, taken on
  the parse thread with the rest, and the pane applies it right after the restore, on the delivery
  thread and in stream order (`TerminalPane.ApplyRestoredTitle`, `TerminalPane.ReconcileStreamState`).
  All of it is additive JSON in the snapshot payload: a peer that does not know a member skips it, and
  a payload without it restores as before.
  *Title:* from the parser state the snapshot already had (`AnsiParserState.WindowTitle`), with
  whether a title was requested at all (`title_set`), since the parser's title is empty both for no
  request and for an explicitly empty one; a title over the parser's retention bound (8 Ki characters)
  is not applied.
  *Working directory:* `TerminalStateSnapshot.WorkingDirectory` (`cwd`), the session's last OSC 7
  directory the stream reported (a restored session's seed is not a report, so a snapshot carries none
  until the stream reports one), applied through the parser's own callback when it differs from what the
  pane's parser last reported for this session (nothing, after a reconnect). A directory over 4096
  characters is left out of a snapshot, and, when a snapshot is over its limit, the optional metadata is
  shed one piece at a time by serializing again (the directory, then the title flag, then the tracked
  marks; never rows), and only when that can bring it under: a snapshot over its limit by more than the
  metadata it carries could weigh is not serialized again (that runs on the parse thread). A `readScreen`
  capture carries none of it (its reply carries the directory itself, its readers have no use for the
  marks, and it counts the snapshot against a size cap), so a long OSC 7 cannot make an attach fail or a
  resync drop the client. `sessionChanged` reports the same value but is coalesced and not positioned in
  the stream, so it can arrive on either side of the snapshot; the pane does not take it from there.
  *OSC 133 marks:* `TerminalStateSnapshot.Shell` (`shell`) carries the buffer's tracked marks (the `B`
  mark, the output region's start, the input-window flag) as rows of the snapshot, counted from its first
  exported scrollback row. The exporter's scrollback generation and absolute row are process-local and
  are not sent: the importer anchors each mark again with its own (`TerminalBuffer.ImportState`), and
  drops one whose line the snapshot does not carry (a command-input mark one row past the buffer, or a
  negative row, is refused). So that the marks are the ones a pane would hold, the daemon keeps them as a
  pane does from the same parser callbacks: the output region is taken at `C`, and both marks go at `D`
  (`HeadlessTerminalSession.TrackShellIntegration`). A prompt with a right-prompt boundary
  (`133;P;k=r`) is not carried: that boundary is per-row prompt-part state which is not exported, and a
  restored mark without it would read the right prompt as part of the command, so the restored buffer has
  no input mark and a closed window, and Command Assist waits for the next prompt. A prompt that has not
  painted its right prompt yet at the cut is carried with the prompt's own first line (`shell.prompt`, a mark
  like the others, sheddable with them), and the importer anchors the prompt parts there, or at the input mark
  when the snapshot has none (a snapshot that says `shell.noprompt` is of a buffer that had no anchor, and has none
  restored: a `P;k=r` with no `A` is not recorded there either), so a `P;k=r` painted after the cut is still recorded and still ends the command
  line, also on a prompt of several lines whose input row is later edited.
  *Prompt:* Command Assist reads the command line from the buffer's mark and input window, so a restored
  prompt reads as it did before; what the buffer cannot carry is the `B` event, by which Command Assist
  learns that the session is instrumented and where the prompt's anchor is. The pane therefore raises the
  parser's `B` callback once after a restore that ends at the input window, with the mark the restore
  placed.
  *Command text:* the daemon says whether a command runs at the cut (`running`, a member of the snapshot
  itself, not of `shell`, which a snapshot over the frame cap sheds: its parser saw a `C` and not yet the
  `D`), since the buffer cannot (a closed input window is also what a session has before its first prompt
  and between a `D` and the next `B`). Absent means not said (an older daemon, or shed to fit), and a
  client leaves what it knows alone; present, it is the daemon's word. A restore that leaves a command
  running marks that command's text as unknown. The command's own `D` clears it, and so does a prompt the
  stream itself starts (a main-screen `B`, as in the daemon: no command runs there, whatever became of the `D`), and so does a live `C` that supplies the command's text (the pane heard that command start), and so does a
  snapshot that says none runs. The daemon's own flag follows the same rule: a `B` that opens the main screen's
  input window clears it, so a pane restored at that prompt is told what a pane that parsed it would know. While it is set the `D` hands its failure insight and its long-command notice no
  text, so that another command's remembered text is never paired with that command's output. The
  remembered text itself stays, for a failure the pane already saw. A restore at a prompt, or with
  nothing run, marks nothing.
  *Binding to the session, without a lock.* What a restore writes is bound to the session it is for by
  identity: the pane keeps one `StreamState` (the directory last reported, the text-unknown flag, whether a restore's `B` told Command Assist the session is
  instrumented: the pane-wide latch is the stream's own) per
  session, begun the first time the pane's own session asks for it, and a restore, or a directory callback
  running for it, of a session that is not the pane's now (whether or not its state is still cached) finds
  there is no state for it and writes nothing. The question is asked after the published state is read, so
  a lookup held between the two cannot publish over its successor's; the directory callback takes the
  lifecycle tracker before it asks, since the pane clears the tracker and arms the next session's only after
  it has let go of the session.
  The UI updates it posts and the events the lifecycle tracker queues for Command Assist carry the session
  and are dropped if the pane follows another when they run. No lock is held across the import. (A gate
  shared by the restore, the directory callback and the pane's reset for a new session was tried first: held
  across the import it waits for the buffer's write lock, which an earlier connection's delivery holds while
  its own directory callback waits for the gate, so a reconnect that reuses the buffer could freeze the
  pane. The regression test holds the write lock, as that delivery does, while a restore waits for it and the
  callback runs.)
  *What the pane does not replay:* the other lifecycle marks in skipped output (a prompt's `A`, a
  command's `C` and `D`). A command whose end fell in skipped output still shows as running in the
  agent status and its output panel, and the pane's last exit code stays stale, until the next command
  starts or ends. Replaying them is separate work (PR "Replay skipped command marks after a mux
  resync"): the daemon would carry a bounded list of the marks its parser raised, and the pane would
  raise those it has not seen.
  **Known limits.** (1) *Scrollback past the attach's row count.* The window's scrollback after a
  resync, as after an attach, is at most the attach's row count (`MaxAttachScrollbackRows`, 20 000
  by default), so a pane that keeps more history than that has less than the daemon does. Keeping
  the pane's own older rows across the restore does not close this: the rows that are missing are
  the ones between what the pane had parsed and the snapshot's first row, which the pane never
  held (a flood that makes a window lag can skip far more than 20 000 rows between two snapshots, and
  the older rows kept leave a hole whenever the snapshot starts after the last row the pane saw; where the
  snapshot overlaps what the pane holds, they would not), so what would be kept is, in general, a history
  with a hole in it. They have to be fetched: a paged request for
  the rows before a given row (a few thousand per reply, charged like a snapshot), answered on the
  parse thread, and a way to put older rows at the front of a live scrollback. The second part is
  why this is not done here: the scrollback store only appends and evicts, and image placements,
  text-sizing rectangles, tracked marks, the render row cache and the selection all number rows
  from its front. It would serve a plain attach as well, which has the same limit. (2) *Effects
  that are events, not state:* a bell, a desktop notification (OSC 9/99/777), an OSC 52 clipboard
  write and a progress report (OSC 9;4) in the skipped output do not happen in the window, and the
  failure insight is not raised for a command the window never saw accepted (its text is not known),
  and a long-command notice for one is raised without the command's name. The snapshot's `running` says
  that a command runs, not which: a resync that lands in the middle of a command the window did hear
  start (it parsed the `C` and captured the text) marks that command's text unknown too, so its failure
  insight and the name in its notice are lost; telling the two apart would take the stream position of
  the `C` (or an execution id) in the snapshot. An event the restore queued for
  Command Assist is checked against its session when the dispatcher runs it, not atomically with the
  controller's write: a reconnect that lands between the two is not excluded (a session-owned assist context
  would close it). The `B` the restore raises is a prompt repaint to Command Assist, so it clears an Escape
  dismissal of the bubble at an unchanged prompt, as a live repaint's `B` does. A title over 8 Ki characters
  is not restored. (3) The kitty click-prompt region and the OSC 133 `P` prompt-part marks are not in the
  snapshot; the next prompt sets them again. (4) *Native SIXEL images.* A pane's image owners stay
  charged to the 256-placement / 64 MiB budget until a later frame disposes them, and a restore
  reserves a second owner for every image in the snapshot first. A pane showing more than half the
  budget (129 placements) therefore cannot restore a snapshot of the very images it shows, and on
  a resync lets go of its session. Fixing that is separate work (PR to follow this one). A client that did not offer `resync` (an older build, a hand-written one) is disconnected
  exactly as above. Rejected alternatives: reconnecting the dropped client on its own (every pane of
  the window pays for one pane's flood, and the client cannot tell this drop from a dead daemon), and
  slowing the pty read to the slowest client (one stuck client would stall the shell).
- #473 asked for a geometry *rejection ceiling* (not a clamp). The ceiling lives at the transport
  boundary, on the client, where the payload's origin is known. `ValidateBufferState` stays
  structural.

## 8. Allocation budget on the output path

Per chunk: one tap copy (the array the data queue holds), the `string` that
`AnsiParser.Process(string)` requires (the same as every existing consumer), and, only when at
least one client is attached, one `ArrayPool` frame buffer shared by every attached client and
returned when the last sender has written it. Adding a span overload to `AnsiParser.Process` is out
of scope, because it would touch the VT hot path.

## 9. Deliberate differences from the task text

1. **Control frames use JSON envelopes with a method name** (`Request`/`Response`/`Notification`,
   following `Ntilde.AgentHost.Contracts`) rather than one kind byte per message. Data frames are
   binary. `Attached` is the binary `Snapshot` frame, correlated to the `attach` request by id,
   because base64-in-JSON would add a second 4/3 inflation to a payload that is already base64 cells.
2. **`spawn` has no SSH descriptor.** `SshSessionDescriptor.InteractionHandler` is a live object and
   cannot cross a wire. SSH through the mux is a later phase.
3. **Recording and flight frames carry `sessionId`.** The task text listed some of them without one,
   but every one of them is per session.
4. **The PtySmoke test lives in `tests/Ntilde.App.Tests`.** That is where the real
   `DefaultTerminalSessionFactory` and the `rusty_pty` native library are. `Ntilde.Mux.Tests`
   stays hermetic, with no native dependency.
5. **`client_too_slow` is recorded server-side, not delivered.** The peer is by definition not
   reading, so the reason cannot travel. It is the connection's `CloseReason` and is logged.
   (Since 2026-12-04 a client that offered `resync` is skipped ahead by snapshot instead, §7.)
6. **Subscribe, then attach:** `MuxClient.OpenSession(id, …)` returns an unattached
   `MuxClientSession`. The caller wires events, then calls `AttachAsync`, so no event can be raised
   before a handler exists and nothing has to be buffered.
7. **One delivery thread per connection,** not per session. All sessions on a `MuxClient` share its
   reader thread, which preserves frame order trivially.

## 10. Tests

`tests/Ntilde.Mux.Tests` (new, xunit.v3) uses a scripted fake `ITerminalSession` +
`ITerminalByteOutput` that emits given chunks with given splits and records `SendInput` and `Resize`.
Equality is `TerminalStateAssert.AssertEquivalent`, the Phase 0 parity comparison extracted from
`ParityHarness` and linked in, covering both screens, scrollback, all cursors, tab stops, modes,
kitty stacks, grapheme state, hyperlinks, and parser state. The coverage list is the task's §4,
verbatim. `ParityCorpus` is linked in as well, so the mid-stream attach tests run the same 36
streams Phase 0 proved.

## 11. Open questions carried to Phase 2

Recorded in the PR description at the end of the phase: daemon hosting and discovery, `TerminalPane`
attach wiring (parser construction from `ForceConPtyFiltering`, `StreamResize` → local resize when
`OrdersResizeInStream`), resize plumbing in `TerminalView` (latest-wins versus pane-local size),
render-scaling semantics of `cellWidthPx`, kitty graphics (the mux parser has no image decoder, so
images live only in clients and are absent from a reattach snapshot), and moving snapshot export off
the buffer read lock.
