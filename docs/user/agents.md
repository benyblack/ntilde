# Agents

Use **Agent Arena** to compare independent fixes, **Agent Output** to view Markdown beside a
pane, and **Agent Access** to let tools interact with terminal sessions over MCP.

## Agent Arena

Open the command palette with `Cmd+Shift+P` on macOS or `Ctrl+Shift+P` on Windows and Linux.
Choose **New Agent Arena…**. You can keep using the terminal while the comparison runs.

1. Select the root of a clean local Git repository with at least one commit. Arena starts from
   the active local pane's project when it can find it. Save and commit your work first.
2. Describe one task. Choose two or three installed, signed-in CLIs from **Claude Code**,
   **Codex** and **OpenCode**. Each uses its own configured model and credentials.
3. Give a tracked test folder relative to the repository root, for example `tests`. Arena
   asks for new tests there and rejects patches that edit or delete existing files in that folder.
   Everything outside it is part of the implementation.
4. Enter a command that discovers the new tests and can run in a fresh checkout. For a Python
   project this might be `python3 -m unittest discover -s tests`. Include any required setup.
   Ignored files such as installed dependencies do not carry over. Commands run in `/bin/sh`
   on macOS and Linux or Windows PowerShell on Windows.
5. Optionally select a **referee folder** outside the repository. Put only your extra test
   files and their fixtures here. Arena copies them relative to the test folder you chose in
   step 3. For example, with `tests` as the test folder, a referee file `test_permissions.py`
   becomes `tests/test_permissions.py` during referee checks. Use new file names and make sure
   the same command discovers them. Leave the field empty to skip this step.
6. Leave blind review on to randomize the labels and hide identities. Choose **Start arena**.

**Use trusted projects only.** Git worktrees separate the files but share Git metadata.
Agents, proposed code and tests run locally with access to your account. The selected providers
can receive task and repository data and charge for usage. Arena requires no MCP access.
Each CLI runs noninteractively, so a tool that needs approval may fail. Arena looks for
`claude`, `codex` and `opencode` on the application PATH, including common desktop install
locations. On Windows use native executables. OpenCode needs the standalone mode available in v2.

### Hidden referee tests

Arena snapshots the folder before starting the agents. It keeps both the path and the files
out of the prompts and participant worktrees. After the agents finish, the **Referee** column
runs your tests against the baseline and each implementation separately. A referee failure on
the baseline can confirm the bug. After revealing, check the test names and counts in the logs
to verify discovery. Arena never includes referee files in the patch you apply.

Use a dedicated folder of trusted tests with up to 256 files, 16 MiB total and 1,024 entries
including subdirectories. Avoid symbolic links, Git metadata and files that already exist under
the test folder. Worktrees share local machine access. An agent could search elsewhere on disk,
and the proposed code can read the tests during verification. Keep secrets out of the folder.

### Reading the comparison

Each row starts with the same commit, either unchanged (**Baseline**) or with one implementation.
The **Original tests** column runs your command without added tests. Each other column adds
just one participant's tests or the referee suite. Each cell runs in a fresh worktree.
Three participants can mean 16 runs of your command, or 20 with referee tests. The timeout
applies separately to each participant and each check. **Cancel run** stops the comparison
and cleans up temporary worktrees. Closing Ntilde during a run requests cancellation and
waits for cleanup. If Git has already started applying a patch, Ntilde lets it finish.

Run checks in the foreground. Arena terminates remaining members of the command’s Unix
process group or Windows job when the launcher exits, times out or is canceled. A program
that detaches into a different Unix process group can escape that cleanup. A forced exit
or OS shutdown can interrupt worktree removal. If Git refuses to remove a worktree, Arena
records its path in the debug log. Run `git worktree list` in the original repository to
inspect any remaining checkouts.

A pass means the command exited successfully. A test that passes on the baseline may have missed
the bug or may not have run. A failure can also be a compile error or a missing dependency.
**N/A** means the required patch was missing. Check the original suite and the baseline before
drawing conclusions.

Select a patch to inspect its diff. Blind review masks common provider names in the preview and
hides detailed output. Code style and other clues can still identify an author. Choose your
preferred patch to reveal the names and complete diffs. Select a matrix cell to inspect the
captured output. If nobody submitted an implementation, errors are visible immediately.

**Apply selected patch…** asks for confirmation before writing the selected implementation and
its own tests to your working tree. Arena checks the original commit and requires a clean
checkout again. Avoid editing files or switching branches during application. Other programs
can still change the checkout between the final check and the write. Changes remain unstaged. Arena does not commit or push them. Closing the window
or starting another run discards the comparison. A crash can leave temporary worktrees behind.

## Agent Output panel

Coding agents print a lot of markdown into a terminal, where it shows as raw `##` and backticks. The
Agent Output panel renders that output beside the pane while it streams. It refreshes periodically
even when output keeps arriving, and shows the final result when the command finishes.

**Opening it.** An **MD** button fades in at the top right of a pane when its recent output looks
like markdown; click it to open the panel. If you open the panel with nothing tracked yet, it shows
the latest response already on screen, with prompt lines trimmed.

The panel belongs to its pane. It stays hidden while a fullscreen program owns the screen and comes
back by itself when that program exits.

**The header:**

- **Render** shows fenced blocks as formatted documents. Turn it off to see them as plain code.
  Diff fences are shown as diffs either way.
- **Copy** copies the raw markdown, not the rendered text.
- **✕** closes the panel.

## Agent Access (MCP)

Ntilde can expose your live terminal sessions to AI agents through a local
[Model Context Protocol](https://modelcontextprotocol.io) server. **All of it is off by default.**
With it off there is no live endpoint at all, and the server answers only its offline tools
(validators and terminal reference).

### Turning it on

Settings → **Agent Access** has three switches, each building on the one before
([Settings](settings.md#agent-access)):

- **Agent access (observe)** lets an agent list sessions, read the screen and scrollback, ask a
  session's status, wait for events, and capture a pane as a PNG (`capture_screen`; the picture
  shows everything drawn in the pane, inline images included).
- **Agent replay export** also lets an agent save a session's recent output as a replay file.
  Exports hold output and window resizes only, never anything you type.
- **Agent access (act)** also lets an agent type into, open and close sessions. Every action is
  recorded. An SSH connection must also be allowed one by one: tick **Allow AI agent access to this
  connection** in its profile ([SSH](ssh.md)).

### Connecting an agent

Ntilde ships its MCP server as the program `ntilde-mcp` (`ntilde-mcp.exe` on Windows), which
needs nothing else installed. For **Claude Code**:

```sh
claude mcp add ntilde -- ntilde-mcp
```

`ntilde-mcp` is on your `PATH` after installing with the Windows installer (open a new terminal
first), the `.deb` (`/usr/bin/ntilde-mcp`), the Arch package or the Homebrew cask. Otherwise give its full path:

| Installed from | `ntilde-mcp` is at |
|---|---|
| Windows installer | `%LOCALAPPDATA%\NtildeApp\current\ntilde-mcp.exe` |
| Windows `.zip`, Linux `.tar.gz` | next to `Ntilde.exe` / `Ntilde` |
| macOS `.pkg` or `.zip` | `/Applications/Ntilde.app/Contents/MacOS/ntilde-mcp` |

The AppImage carries it too, but inside the image, where an agent cannot start it: use the `.deb`
or the tarball for agent access. For **Claude Desktop** or **VS Code**, give the same path as the
server's `command`, with no arguments.

### What an agent can do

| Tool | Needs | What it does |
|---|---|---|
| `list_sessions` | observe | Lists the window's sessions (and, with persistent sessions, the multiplexer's windowless ones) |
| `read_screen`, `read_scrollback` | observe | Reads a session's text |
| `get_session_status` | observe | Whether it is running, waiting for input, idle or exited, with the command in flight and its exit code. Precise with [shell integration](shell-integration.md), a guess without it. |
| `wait_for_events` | observe | Waits for status changes, finished commands (with exit code and duration), bells, stalls, and sessions opening or closing |
| `capture_screen` | observe | A PNG of the pane |
| `export_replay` | replay export | Saves recent output as a replay file |
| `send_input`, `spawn_session`, `close_session` | act | Types into, opens and closes sessions |

The server also has offline tools that need no switch: JSON validators for settings, themes and SSH
profiles, and explanations of escape sequences.

With persistent sessions on, an agent also sees the shells the multiplexer keeps that no pane of the
window shows ([Agents and windowless sessions](persistent-sessions.md#agents-and-windowless-sessions)).

### SSH sessions an agent opens

An agent can open an SSH profile only if you allowlisted it. On the native SSH backend, such a
session never shows a host-key or password dialog: it would open over the shell you are typing in.
It signs in only with what needs no question: a host key you already trust, a password saved for
the profile, or, with connection multiplexing, a connection one of your tabs already has open. If
the server asks for anything else (a host key you have not trusted, a password Ntilde has none saved for,
a key passphrase, a one-time code), the session ends. Its tab says what the server asked, and
pressing Enter there connects as you, with the usual dialogs. The agent is told why its session
ended, and once you have signed in it carries on in that same tab. A profile set to keep its
sessions running on the remote host works the same way, on either backend.

So before you allowlist a profile, connect to it once yourself, trust its host key, and save its
password. In an ordinary tab on the OpenSSH backend, ssh asks in the terminal itself, in the
agent's tab.

### Seeing what an agent did

A pane shows a live indicator while an agent reads, captures or acts on it, and its tab is marked
too ([Indicators](tabs-and-panes.md#indicators)). Every acting call, allowed or refused, is recorded
in the **agent activity journal**, as is every read of a windowless session. Open it from the title
bar's … menu → **Agent Activity...**, or put its button in the title bar from Settings → Tabs &
title bar.

To see a session as an agent saw it, open the replay file it exported with **Open Recording...**
([Recording](terminal.md#recording-and-replay)).
