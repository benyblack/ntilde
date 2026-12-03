---
title: 'Ntilde, Ghostty, Windows Terminal and iTerm2 compared'
description: 'A feature-by-feature look at where Ntilde stands against the three terminals people most often ask about, including the places where it is still behind.'
date: 2026-11-02
author: Behnam
---

People who try Ntilde usually already use something else: Ghostty, Windows Terminal or iTerm2. So
they ask the same question: what does Ntilde do that my terminal doesn't, and what will I give up?
This post answers it with one table per area, and it covers the places where Ntilde is behind as well
as the places where it is ahead.

*Updated 3 December 2026:* key-to-screen latency was measured again after we found a timing error in
the benchmark (details under [Performance on macOS](#performance-on-macos)), and the memory fix
shipped in 0.15.1. *Updated 2 December 2026:* the comparison now covers **Ntilde 0.15**, **Ghostty 1.4**, **Windows
Terminal 1.25** (with notes on the 1.26 preview) and **iTerm2 3.7.9**. All four move fast, so some
cells will go out of date. If you spot one that has, please
[open an issue](https://github.com/benyblack/ntilde/issues/new) and we'll fix it.

**Legend:** ✅ supported · ⚠️ partial or with limits · 🛠️ in development · ❌ not supported

## What changed since November

- **Ntilde closed most of the protocol gaps this post listed.** The other four Kitty keyboard enhancements
  (0.12 had the first),
  styled and colored underlines, Sixel scrolling, Kitty animations and Unicode placeholders, click
  to move the cursor on the prompt, and notifications from programs over OSC 99 and 777 all shipped
  in 0.13–0.15.
- **We added a performance section.** We measured Ntilde, Ghostty and iTerm2 on one Mac. Ntilde
  trails Ghostty on bulk output speed (it is faster than iTerm2 on most workloads) and both on
  typing latency, and in 0.15.0 its memory could balloon after colour-heavy output (fixed in
  0.15.1). The numbers are below.
- **The other terminals moved too.** Ghostty 1.4 added Kitty animations and hundreds of themes,
  Windows Terminal 1.25 made the Kitty keyboard protocol stable and can now restore a window's
  layout without its contents, and iTerm2
  3.7 added AI agents that can operate your sessions, floating panes, and tabs on either side.
- **We fixed our own mistakes.** The first version of this post named Ghostty 1.3 and the Windows
  Terminal 1.25 preview, both of which already had newer releases. It also marked notifications
  when a command finishes as missing in Ntilde, though 0.12 already had them.

## The short version

- **Ghostty** has the deepest protocol support, was the fastest at bulk output in our measurements,
  and feels fully native on macOS and Linux. It does not run on Windows.
- **Windows Terminal** is the default on Windows. It is polished and well integrated with the OS, and
  it supports the Kitty keyboard protocol. It runs only on Windows.
- **iTerm2** has the most features of the four on the Mac: tmux control mode, a Python API, triggers
  and AI agents that can work in your sessions. It runs only on macOS.
- **Ntilde** runs on Windows, macOS and Linux, with the same terminal behavior on all three. Its
  focus is on shells that outlive the window and the network connection, a built-in SSH client,
  deterministic replay, and controlled access for AI agents.

## Platform and foundations

| | Ntilde | Ghostty | Windows Terminal | iTerm2 |
|---|---|---|---|---|
| Windows | ✅ x64 | ❌ | ✅ | ❌ |
| macOS | ✅ Apple silicon | ✅ | ❌ | ✅ |
| Linux | ✅ x64 and arm64 | ✅ | ❌ | ❌ |
| UI toolkit | Avalonia (cross-platform) | AppKit/SwiftUI, GTK4 | WinUI | Cocoa |
| Renderer | Skia on the GPU | Metal, OpenGL | Direct3D | Metal |
| License | MIT | MIT | MIT | GPLv2+ |
| Embeddable core | ❌ | ✅ libghostty-vt | ⚠️ ConPTY / conhost | ❌ |

Ghostty, Windows Terminal and iTerm2 each draw their windows with the platform's own toolkit, and
it shows. Ntilde uses Avalonia instead, which is what lets one codebase behave identically
everywhere. The trade-off is that its menus and window chrome look like Ntilde's own on every OS, not
like the host's.

## Windows and everyday use

| | Ntilde | Ghostty | Windows Terminal | iTerm2 |
|---|---|---|---|---|
| Tabs and split panes | ✅ with pane zoom | ✅ | ✅ | ✅ |
| Vertical tab sidebar | ✅ with live preview | ❌ | ❌ | ⚠️ tabs on the left or right |
| Command palette | ✅ | ✅ | ✅ | ✅ |
| Drop-down (quake) window | ⚠️ Windows only | ✅ macOS and Linux | ✅ | ✅ |
| Settings window | ✅ searchable | ❌ text file | ✅ searchable | ✅ |
| Settings apply without restart | ✅ | ✅ | ✅ | ✅ |
| Scrollback search | ✅ | ✅ | ✅ | ✅ |
| Broadcast input to several panes | ✅ | ❌ | ✅ | ✅ |
| Saved layouts | ✅ workspaces and templates | ⚠️ can restore its window layout on macOS (`window-save-state`) | ⚠️ window persistence; workspaces in the 1.26 preview | ✅ window arrangements |
| Bundled themes | 14, plus your own | hundreds | a handful, plus your own | presets, plus import |
| Fonts that work on a fresh install | ✅ JetBrains Mono, Nerd Font symbols | ✅ JetBrains Mono, Nerd Font symbols | ✅ Cascadia | ❌ |
| Ligatures | ✅ off by default | ✅ | ✅ | ✅ |
| Transparency, blur, background image | ✅ | ✅ | ✅ | ✅ |
| Settings backup and restore | ✅ one file, plus automatic snapshots | ❌ copy the file | ❌ copy the file | ✅ sync to a folder |

## Terminal protocols

| | Ntilde | Ghostty | Windows Terminal | iTerm2 |
|---|---|---|---|---|
| `TERM` it advertises | `xterm-256color`, optional `xterm-ntilde` entry | `xterm-ghostty`, own terminfo, installed over SSH by `ghostty +ssh` | `xterm-256color` | `xterm-256color` |
| Kitty keyboard protocol | ⚠️ all five enhancements, with a few key-combination limits | ✅ | ✅ | ✅ |
| Kitty graphics | ⚠️ animation and Unicode placeholders; no relative placement or shared-memory transfer | ✅ including animation | ❌ | ✅ |
| Sixel | ✅ on macOS and Linux; ⚠️ on Windows, where ConPTY can filter it | ❌ | ✅ | ✅ |
| iTerm2 inline images | ✅ | ❌ | ❌ | ✅ |
| Styled and colored underlines | ✅ | ✅ | ✅ | ✅ |
| Hyperlinks (OSC 8) | ✅ | ✅ | ✅ | ✅ |
| Clipboard from programs | ⚠️ OSC 52 writes only; kitty's OSC 5522 content reads ask first, in non-persistent tabs | ✅ reads ask first | ⚠️ write only | ✅ reads are opt-in |
| Shell integration (OSC 133) | ⚠️ marks; click to move the cursor only in non-persistent local tabs, for shells that ask (fish does) | ✅ includes click to move the cursor | ✅ marks | ✅ |
| Notification when a command finishes | ✅ opt-in, for commands of 30 s or more in a pane you aren't looking at (needs shell integration); program toasts (OSC 9, 99, 777) are a separate opt-in | ✅ | ❌ OSC 777 in the 1.26 preview | ✅ |
| Synchronized output | ✅ | ✅ | ✅ | ✅ |
| Checked against a conformance suite in CI | ✅ | ✅ fuzzed | — | — |

Ntilde refuses requests from programs to *read* your clipboard through OSC 52. Any program on any
remote host could otherwise ask the terminal what you last copied. Programs that use kitty's newer
clipboard protocol (OSC 5522) can ask to read it, in tabs that don't keep their shell running after
the window closes. Reading the contents asks you first, and closing the prompt denies the read;
listing which formats are on the clipboard does not ask. *Allow once*
covers that one read. *Allow this session* lets any program in that terminal that presents the
same name and password read again without asking, until the terminal is reset or closed. If a program has
turned on kitty's paste mode for this protocol and you paste, it can fetch that paste's contents
once, within 15 seconds, without a second prompt.

## Sessions, remote work and automation

| | Ntilde | Ghostty | Windows Terminal | iTerm2 |
|---|---|---|---|---|
| Shells survive closing the app | ✅ built in | ❌ | ❌ restores text, not programs | ✅ |
| Remote shells survive a dropped network | ✅ built in | ❌ | ❌ | ⚠️ through tmux |
| tmux control mode | ❌ | ❌ | ❌ | ✅ |
| Built-in SSH client | ✅ tabs can share one connection | ❌ uses `ssh` | ❌ uses `ssh.exe` | ⚠️ `it2ssh` wraps the system `ssh` |
| Remote file browser | ✅ SFTP sidebar | ❌ | ❌ | ⚠️ upload and download |
| Record and replay a session | ✅ deterministic, renders headless | ❌ | ❌ | ⚠️ Instant Replay, in memory |
| Command suggestions | ✅ Command Assist | ❌ | ⚠️ experimental | ⚠️ autocomplete |
| AI agents | ✅ MCP server with read and act opt-ins (not from the Linux AppImage) | ❌ | ⚠️ experiments only | ✅ AI chat that can operate sessions, agent hooks |
| Scripting | ⚠️ CLI and MCP | ⚠️ AppleScript | ⚠️ `wt.exe` arguments | ✅ Python API, AppleScript, triggers |
| Automatic updates | ✅ | ✅ | ✅ | ✅ |

## Performance on macOS

We measured Ntilde, Ghostty 1.4.0 and iTerm2 3.7.9 on one Apple M5 Max running macOS 27, each with
a font-size setting of 12, running the same shell script. The throughput, latency and memory runs used a 120×40
window; cold start launched Ghostty at 120×40 from its command
line and Ntilde and iTerm2 at their configured sizes. Ntilde and Ghostty otherwise ran with
their default settings, apart from turning Ntilde's update checks off (its default font size is 14). iTerm2 ran with the profile already installed on that Mac, whose font is Noto Mono
instead of iTerm2's out-of-the-box Monaco. Scrollback was left at each terminal's own setting:
10,000 lines in Ntilde, 50 MB in Ghostty and 1,000 lines in iTerm2, which could favour iTerm2 after
long scrolling output; the memory test below redraws a single screen, so it fills no terminal's
scrollback. Ntilde was the NativeAOT release build of `main`
at `0e635309`, 17 commits after the `v0.15.0` tag. None of those commits change the glyph atlas or
the drawing code, so 0.15 has the same memory problem, but we did not measure the release itself. Windows Terminal runs only
on Windows, so it isn't in this table. The method and raw data are in
[#1157](https://github.com/benyblack/ntilde/pull/1157).

| | Ntilde | Ghostty | iTerm2 |
|---|---|---|---|
| Bulk output (MB/s, higher is better) | 25–57 | **140–239** | 4–34 |
| Key to screen, median (ms; re-measured 3 December) | 44.7 | **33.7** | **31.9** |
| Cold start to first output (ms) | 375 | **318** | 699 |
| Memory 30 s after 20 MB of colour-dense output (app plus its helper process) | 2.2 GB before the fix (the app alone, after one more frame); about 230 MB with it | **77–229 MB** | about 745 MB |
| Peak memory since launch (app process only) | 6.1 GB before the fix; about 470 MB with it | **247–255 MB** | 572–885 MB |

Before the fix, Ntilde only fell to that 2.2 GB once it drew another frame. In runs where no
frame followed, the app alone stayed at about 6.1 GB, after peaking at 6.3 GB.

Ghostty is well ahead on throughput: a 50 MB build log takes about 1.6 seconds in Ntilde and 0.23
in Ghostty. From key press to screen, Ghostty and iTerm2 are within 2 ms of each other, a tie by the
5 ms the benchmark treats as one, and Ntilde is about 11 ms behind Ghostty and 13 ms behind iTerm2. Those are medians of 600 key presses per terminal over three sessions, and the sessions
vary more than the gaps do: per session, Ntilde trailed iTerm2 by 3.5–22 ms and Ghostty by 0.1–15 ms, but
it was the slowest in every session.

The first version of this table gave 46.2, 42.4 and 32.4 ms. The benchmark started its timer before a
focus check that took about 12 ms, so every reading included that time. We fixed the benchmark and measured
again on 3 December, with the NativeAOT build of `main` at `45473722a` and the same Ghostty and iTerm2
versions. That build includes the memory fix, which changes how Ntilde draws (not how it handles input),
and drawing the echoed key is part of what this test measures. In that run each keystroke was also timed the old
way, and the old readings came out exactly the new ones plus the check, which took about 12 ms in every
terminal. The first run used the same timer, so its figures were inflated by a similar amount for all
three, but we can't measure that run's offset now, so don't subtract 12 ms from them as an exact
correction. The gap to iTerm2 is about the same as before (about
14 ms then, 13 ms now). The gap to Ghostty isn't: it was 4 ms, which the benchmark counts as a tie, and
it is 11 ms now. The two runs differ in both the benchmark and the Ntilde build, so the change can't be
put down to either one, and given how much sessions vary, read both gaps as approximate.

The memory test writes 20 MB of text
in which every cell has its own colours. Before the fix, drawing new glyphs into the glyph atlas while
cached rows still referenced it made Skia copy all 4 MB of it, hundreds of times per burst. After
CJK text the same problem left Ntilde at 5.2 GB. The fix
([#1158](https://github.com/benyblack/ntilde/pull/1158), which also carries
[#1159](https://github.com/benyblack/ntilde/pull/1159)) shipped in 0.15.1 and brings these
to a few hundred megabytes. The "with it" figures come from the NativeAOT build of `main` at `9b11d0a30`,
after the merge. [From 5.2 GB to 320 MB](/blog/memory-after-colour-heavy-output/) tells how we found and
fixed it.

## Where Ntilde is different

**Your shells outlive the window.** Ntilde runs your shells in its own background process. Close the
window, crash or install an update, and every tab comes back to the same shell, screen and
scrollback included. For SSH tabs it does the same on the remote host, so a dropped network or a
laptop that went to sleep costs you nothing. iTerm2 gets part of the way with tmux control mode.
Ntilde builds it in, with no tmux on either end. See
[persistent sessions](/docs/persistent-sessions/).

**SSH is built in.** New connections use Ntilde's own SSH client. It stores passwords in the OS
keychain and supports jump hosts, port forwarding and ssh-agent, lets a profile's tabs share one
connection, and adds an SFTP file sidebar to the pane. You can still choose OpenSSH for any profile.
See [SSH and file transfer](/docs/ssh/).

**Replays are deterministic.** Ntilde records what programs write to the terminal and can replay
it later, on any machine and with no window, so that output comes back exactly as it was (colours
follow the viewer's theme, and text the terminal echoed locally for a program isn't recorded).
That is how we test the renderer, and it lets you see what an AI agent did in your terminal, frame
by frame. Images are the weak spot: Kitty animations don't play in a replay, and some Kitty images
don't come back at all.

**AI agents get controlled access.** An MCP server, included with Ntilde (on Linux, from the `.deb`, the
Arch package or the tarball, not the AppImage), lets Claude Code
and other agents read your live sessions, and separately, act in them. Both permissions are off by
default and turned on independently, SSH hosts need to be allowlisted, and every action an agent
takes is logged where you can see it. See [agent access](/docs/agents/).

**Correctness is tested in CI.** Every VT feature Ntilde claims is a row in a
[conformance matrix](https://github.com/benyblack/ntilde/blob/main/docs/vt_coverage_matrix.md) that
names the tests behind it, and CI fails the build if a claim loses its evidence.

## Where Ntilde is behind

- **Speed:** bulk output is 2.4–9.3 times slower than Ghostty, and a key press takes about 13 ms
  longer than in iTerm2 and 11 ms longer than in Ghostty to reach the screen.
- **Memory in 0.15.0:** colour-heavy or CJK output could take Ntilde to several gigabytes. 0.15.1
  fixes it and brings it to a few hundred megabytes.
- **Capability advertising:** Ntilde still sets `TERM=xterm-256color` by default. Its own
  `xterm-ntilde` entry describes the extras, but you have to install it and switch `TERM`
  yourself, where Ghostty's `ghostty +ssh`, or its opt-in SSH integration, can install its entry
  on a remote host for you.
- **Platforms:** no Intel Macs and no native Windows Arm64 build (the x64 build runs on
  Windows on Arm), and the drop-down window works only on
  Windows.
- **tmux control mode:** iTerm2 is still the only one of the four with it.
- **Polish:** Ghostty has a far larger theme collection, and on macOS iTerm2 and Ghostty feel more
  at home than a cross-platform UI can.

## What's next

Our next work is performance, in the order the measurements above put it: the memory fix shipped in
0.15.1, so next is bulk output throughput, then key-to-screen latency. We'll update this post with new numbers when
each one lands.

To try Ntilde, [install it](/#install) on Windows, macOS or Linux.

## Sources

- [Ghostty 1.4.0 release notes](https://ghostty.org/docs/install/release-notes/1-4-0) and
  [configuration reference](https://ghostty.org/docs/config/reference)
- [Windows Terminal releases](https://github.com/microsoft/terminal/releases), including 1.25.3131.0
  and the 1.26 preview
- [iTerm2 downloads and release notes](https://iterm2.com/downloads.html)
- Ntilde: [CHANGELOG](https://github.com/benyblack/ntilde/blob/main/CHANGELOG.md),
  [conformance matrix](https://github.com/benyblack/ntilde/blob/main/docs/vt_coverage_matrix.md),
  and the [performance comparison](https://github.com/benyblack/ntilde/pull/1157)
- Terminal compatibility tables for the
  [Kitty keyboard protocol](https://terminfo-dev.pages.dev/extensions/kitty-keyboard-protocol) and
  [Kitty graphics](https://terminfo-dev.pages.dev/extensions/kitty-graphics-protocol)
