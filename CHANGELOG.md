# Changelog

User-facing changes, newest release first. This file starts with 0.12.0: the notes for earlier
releases are on [GitHub Releases](https://github.com/benyblack/ntilde/releases).

## 0.17.0

0.17.0 adds Agent Arena, which gives the same task to several coding agents and lets you compare
their patches.

### Agent Arena

- Open **New Agent Arena…** from the command palette to give the same task to two or three of
  **Claude Code**, **Codex** and **OpenCode**. Each agent proposes a patch and tests in its own
  Git worktree.
- Compare each patch against the original tests and the agents' tests. You can also add your own
  hidden referee tests and run them against the baseline and every patch.
- Review diffs and test results blind. Choose a patch to reveal the agents’ names, then confirm
  before applying the patch and its tests as unstaged changes. See [Agent Arena](docs/user/agents.md#agent-arena).

## 0.16.2

0.16.2 fixes closing tabs and panes while animations are on, reconnecting after the multiplexer
connection drops, and two problems with Sixel images.

### Fixes

- **Closing tabs and panes in quick succession works again.** With animations on, closing a tab
  while the previous one was still animating could leave a dead tab behind, or keep the window
  open after its last tab. Closing a second pane right after the first could be refused, and
  closing the window at that moment could leave the pane's shell running. A closing split pane
  now shrinks as a plain block instead of showing its last content.
- **Enter reconnects after a drop during attach.** If the multiplexer connection dropped while a
  pane was still attaching, the pane could show "Multiplexer attach failed" and ignore Enter. It
  now shows the disconnected message, and Enter reconnects.
- **Panes with many Sixel images stay attached.** In a persistent session, a pane showing more
  than 128 Sixel images could disconnect when it had to catch up with heavy output. It now keeps
  the images it already shows.
- **No pause while an older session decodes a Sixel image.** In a persistent session that still
  uses the older Sixel layout, dropping old images could hold up output and drawing until a
  running decode finished.

## 0.16.1

0.16.1 fixes Persian text in programs that send characters with explicit cell widths (OSC 66),
such as OpenCode.

### Fixes

- **Persian joins and reads right to left in OSC 66 text**, and emoji and wide characters keep
  their cell widths. Turn on **Automatic right-to-left layout** under **Settings → Terminal**. If
  you set `OPENTUI_FORCE_EXPLICIT_WIDTH=0` as a workaround, you no longer need it.

## 0.16.0

0.16.0 adds Persian and bidirectional text, brings back saved SSH workspaces after the remote
multiplexer restarts, and adds one-line installers for macOS, Linux and Windows.

### Text

- **Persian and bidirectional text.** Text with Unicode direction markers is laid out right to
  left where it should be. For programs that leave the markers out, turn on **Automatic
  right-to-left layout** under **Settings → Terminal**.

### Sessions

- **Continue Work** reopens the panes of a saved SSH workspace and reports what it recovered. See
  [Persistent sessions](docs/user/persistent-sessions.md#continue-work-on-an-ssh-project).
- **Standalone multiplexers bring their terminals back after a restart**, each with a fresh shell in
  its last folder. Supported programs can resume too, with a [rule you add](docs/PROGRAM_RESUME.md).
- **Terminal Sessions…** in the **Tab List** and **+** menus lists local and persistent SSH sessions.
- **Agent Inbox** can reopen a pending Pi question in its resumed session.
- **A pane that falls behind heavy output catches up** from a snapshot instead of being
  disconnected.

### Tabs and panes

- **Animations for tabs, panes and other parts of the window**, which follow the system's Reduce
  Motion setting.
- **Move a pane** with the new **Pane: Move Left**, **Right**, **Up** and **Down** palette commands.
- **macOS: Ctrl+Tab and Ctrl+Shift+Tab** switch tabs in the order of the tab strip.

### Terminal output and shells

- **Less work for high-volume output**, and faster terminal reads on macOS.
- **Shells are cleaned up when their session closes** instead of staying behind as zombie
  processes.

### Installing

- **One-line installers** for macOS, Linux and Windows. See [Install](README.md#install).

## 0.15.2

0.15.2 lets the Arch package start on systems where `openssl` is 4.x, and publishes the Linux x64
downloads that 0.15.1 is missing. It has the same app changes as 0.15.1.

### Fixes

- **Arch: Ntilde starts again with OpenSSL 4.** Arch's `openssl` package now ships only OpenSSL
  4, which .NET cannot use, so the app quit at startup with "No usable version of libssl was
  found". The package now depends on `openssl-3`, Arch's package for the OpenSSL 3 libraries.
  If you installed an earlier build, `pacman -S openssl-3` fixes it too.
- **Linux x64 downloads.** 0.15.1 was published without its Linux x64 AppImage, `.deb`,
  tarball and Arch files, because this problem stopped that build. 0.15.2 has them all.

## 0.15.1

0.15.1 fixes how much memory Ntilde keeps after colour-heavy output and draws such output much
faster. It also adds rxvt-unicode's OSC 720 viewport sequence.

### Memory and rendering

- **Far less memory after colour-heavy output.** 20 MB of output in which every cell has its own
  colours left Ntilde at about 2.2 GB, or near 6 GB until another frame was drawn, and the same
  amount of CJK text and emoji at about 5.2 GB. On a Mac they now settle at about 230 MB and
  320 MB. The glyph atlas no longer copies itself while drawn rows still use it, and the CJK
  fallback font is no longer loaded whole on every frame.
  [How we found and fixed it](https://ntilde.com/blog/memory-after-colour-heavy-output/).
- **Faster frames during heavy output.** Frames during that output draw more than ten times
  faster: the median CJK frame fell from 379 ms to 13 ms.
- **No wrong characters when the glyph atlas fills up.** When the atlas was rebuilt in the
  middle of a row, a few characters could be drawn as other glyphs for one frame.

### Terminal compatibility

- **OSC 720** (rxvt-unicode), in ordinary local tabs: `OSC 720 ; n` scrolls the view `n` lines
  back into the scrollback, and `OSC 720 ; 0` or an empty count after the `;` clears the saved
  lines.

## 0.15.0

0.15.0 brings Kitty file transfer and Unicode placeholders to persistent sessions, draws Sixel
images at their real pixel size, and adds the older VT features that vttest checks: VT52 mode,
80/132-column switching, Latin-1 character sets, 8-bit replies, and the New Line, Backarrow and
local-echo modes. Shells can mark prompt parts and let a click move the cursor, modifyOtherKeys
reaches level 3, and combining accents and emoji draw correctly on macOS.

### Images

- **Kitty Unicode placeholders work in persistent sessions**, and survive a reattach. A session
  started by an earlier version keeps refusing them until it ends, so open a new tab.
- **Kitty file transfer (`t=f`) works in persistent sessions.** A program can name an image file
  instead of sending its data. The file is read on the host where the session runs, under the same
  limits as in an ordinary tab. A session started by an earlier version keeps refusing it.
- **Sixel images keep their own pixel size.** An image is placed on the cell grid but drawn at its
  native size on the display's device pixels, instead of being stretched to fill whole cells.
- **An image on a double-size line is drawn where the text puts it**, twice as wide like the rest
  of the line. It was drawn at the single-width position of its column, over the text before it.

### Keyboard and mouse

- **macOS: Ctrl+V reaches terminal programs** (it sends `0x16`), so Vim's visual-block mode and
  the shell's quoted insert work. Cmd+V still pastes.
- **modifyOtherKeys level 3** (`CSI > 4 ; 3 m`) in ordinary tabs: plain letters, digits,
  punctuation and Space are reported as key events too, and XTQMODKEYS reads the level back.
  Persistent sessions stay at level 2.
- **Enter follows New Line Mode** (`CSI 20 h`): it sends CR LF while the mode is set and CR
  otherwise, in the focused pane and when typing is broadcast to a tab.
- **Backspace follows Backarrow Key Mode** (DECBKM, `CSI ? 67 h`): it sends BS while the mode is
  set and DEL otherwise, and Alt+Backspace follows it.
- **Local echo** (`CSI 12 l`, SRM reset): what you type is shown by the terminal when the program
  turns echo off and asks the terminal to do it, in ordinary and persistent panes.
- **Focus reports follow the window.** With focus reporting on (`CSI ? 1004 h`), switching to
  another app and back now sends focus-out and focus-in, not only moving focus between panes.
- In a persistent session with two windows whose cell sizes differ, SGR-Pixels mouse positions use
  the cell size the session reports, so they match `CSI 14 t`.

### Shell integration and tabs

- **Clicking on the prompt moves the cursor there**, for shells that ask for it with kitty's
  `OSC 133 ; A ; click_events=1` (fish does), in ordinary local tabs. A plain click becomes a
  mouse report the shell turns into cursor movement.
- **Prompt parts.** Contour's `OSC 133 ; P` marks parts of the prompt, and a marked right prompt
  is kept out of the command Ntilde reads from the screen.
- **VS Code's command-line and directory records.** OSC 633 `E` supplies the command line, and
  OSC 633 `P ; Cwd=` reports the working directory as OSC 7 does.
- **The tab tooltip shows the full directory** the active pane reports, on a second line under
  the title, in horizontal and vertical tabs.
- **Command Assist keeps the exit code of fast commands.** A command such as `cd` or `true` could
  finish before its history entry was saved, and lose its exit code and duration. The first
  command of a session could also be recorded twice.

### Terminal compatibility

- **VT52 mode** (DECANM, `CSI ? 2 l`): cursor movement, erasing, the graphics set, identify and the
  VT52 keypad codes, until `ESC <` returns to ANSI.
- **80/132-column switching** (DECCOLM, `CSI ? 3 h` / `l`) in a local window with one pane, once
  the program allows it with `CSI ? 40 h` (off by default). The window resizes, and the screen is
  cleared only if the resize succeeds.
- **Latin-1 character sets**: Latin-1 can be designated into G1 to G3, invoked with the locking
  shifts and single shifts (SS2, SS3).
- **8-bit replies.** After S8C1T (`ESC SP G`) replies start with 8-bit C1 controls, and S7C1T
  (`ESC SP F`) goes back. Windows keeps 7-bit replies. Before this, both sequences printed a
  stray `F` or `G`.
- **The visual bell from OSC 555.** A bare `OSC 555` flashes the pane when the visual bell is on.
- **More answers.** `OSC 702 ; ?` reports Ntilde's name and version, as XTVERSION does, and
  DECRQSS reports the protection (DECSCA) and attribute-change extent (DECSACE).
- **Background color erase everywhere.** Lines scrolled in or inserted (SU, SD, IL, DL, a line
  feed at the bottom) and the row Reverse Index (`ESC M`) exposes take the current background
  color, as in xterm.
- **Double-size lines re-wrap when the pane's width changes** (DECDWL, DECDHL). A double-size line
  wraps at half the new width, and widening the pane joins it again. Before this, a pane narrower
  than the line's text cut it for good. The two halves of a double-height line stay together.

### Text and fonts

- **Programming ligatures work again.** The *Programming ligatures* setting, global or per
  profile, had stopped reaching the terminal. Selecting part of a ligature splits it.
- **macOS: combining accents and emoji.** A letter with a combining accent is drawn with the font's
  composed glyph, so the accent stays on its letter, and joined emoji (ZWJ sequences such as
  families) are drawn with Apple Color Emoji instead of a text font.
- **Text-style symbols** (a symbol followed by VS15) are drawn in the text font instead of as a
  missing-glyph box.
- Geometric symbols such as `●` stay inside their cell instead of bleeding into the next one.

### Fixes

- **Scrolled back, the view stays put.** Output arriving while you read scrollback no longer shifts
  the view by a row.
- **Changing the font size keeps the right number of columns.** The terminal could be told one
  column more than the pane could show.

The other changes in 0.15.0 are listed in its GitHub release notes.

## 0.14.0

0.14.0 shows Kitty and iTerm2 images in persistent sessions, makes plain `imgcat` work, shows
notifications sent with OSC 777 and OSC 99, and adds the xterm features that Vim, tmux, `less` and
ncurses programs expect: modifyOtherKeys, wheel scrolling in pagers, the title stack, the visual
bell, left and right margins, and rectangle editing. It also plays Kitty animations, shows images
placed with Kitty's Unicode placeholders, and draws VT100 double-width and double-height lines.

### Images

- **Persistent sessions show Kitty and iTerm2 images**, as other panes do, and keep them when you
  reattach. Before this, only Sixel worked there. A session started by an earlier version keeps
  showing only Sixel until it ends, so open a new tab. Kitty file transfer (`t=f`) is not
  available in persistent panes, and programs fall back to sending the image itself. See
  [Inline images](docs/user/terminal.md#inline-images).
- **Plain `imgcat` works.** iTerm2 3.7's `imgcat` sends images in parts by default, and Ntilde drew
  nothing for them, so you had to run `imgcat -l`.
- **Images keep their shape.** Kitty images, and iTerm2 images that don't ask to be stretched
  (`preserveAspectRatio=0`), fit inside their cells instead of being stretched to fill them.
- **Sixel images are the right size on HiDPI displays.** `CSI 14 t` and `CSI 16 t` now report
  device pixels, as Sixel placement uses, so notcurses and chafa no longer draw images at half size
  on a scaled display. Sixel programs also get answers to XTSMGRAPHICS, which they ask at startup.
- **Kitty graphics:** numbered images (`I=`) get their acknowledgements, transmit-only (`a=t`) no
  longer shows the image, basic deletion works, and payloads whose base64 starts with `G` load.
- **Kitty animations play.** Programs can send frames (`a=f`, raw pixels or PNG), control playback
  (`a=a`: stop, run, loop count, frame gap, current frame) and compose one frame onto another
  (`a=c`). An image holds at most 64 frames, and frames share the 64 MiB image quota. Animations
  also play in persistent sessions and survive a reattach; a session started by an earlier version
  keeps refusing them until it ends, so open a new tab. A replay window holds an animation on its
  current frame.
- **Kitty Unicode placeholders.** An image sent with `U=1` appears on the cells that print
  `U+10EEEE`, so it scrolls, reflows and is erased with the text around it. Persistent sessions
  don't support it yet and tell the program so.

### Keyboard, mouse and notifications

- **More programs can show notifications.** With *Program notifications (OSC 9, 99, 777)* on, OSC
  777 `notify` and kitty's OSC 99 show a toast with a title and a body, as OSC 9 already did with a
  message. OSC 99 actions, icons, buttons and close reports are not supported. See
  [Notifications and progress](docs/user/terminal.md#notifications-and-progress).
- **modifyOtherKeys** (`CSI > 4 ; Pv m`, levels 1 and 2). Vim 9, tmux's `extended-keys` and
  Emacs now get Ctrl+Shift+letter and can tell Ctrl+I from Tab, Ctrl+M from Enter and Ctrl+[ from
  Esc. A program that also asks for the Kitty keyboard protocol gets that instead.
- **The wheel scrolls `less`, `man` and `git log`.** In a full-screen program without mouse
  reporting, each notch sends one Up or Down key (alternate scroll, `CSI ? 1007 h`). It is on by
  default: set `AlternateScroll` to `false` in
  [the settings file](docs/user/settings.md#settings-with-no-page) to keep the wheel inert there.
- **Application keypad** (`ESC =`): keypad keys send their application sequences, and keypad Enter
  sends `SS3 M` while the main Enter key still sends CR.
- **Mouse:** X10 press-only tracking (mode 9) is supported, and legacy mouse reports past column 95
  reach the program intact, locally, over SSH and in persistent sessions.
- **More mouse encodings.** Programs can ask for pixel positions (SGR-Pixels, `CSI ? 1016 h`), in
  the device pixels that `CSI 14 t` reports, and for the older UTF-8 (`CSI ? 1005 h`) and urxvt
  (`CSI ? 1015 h`) coordinate encodings.
- **Programs can change the mouse pointer** (OSC 22) to `pointer`, `text`, `crosshair` or
  `default` in a local tab. The pointer returns to normal when the program exits. Other shapes,
  and Kitty's pointer stack and queries, are not supported.

### Terminal compatibility

- **Vim restores the tab title when it exits** (the XTWINOPS title stack, `CSI 22 t` / `CSI 23 t`).
  Titles are kept exactly as the program sent them, and an empty OSC 0 or 2 clears the title.
- **Visual bell.** Reverse-video mode (DECSCNM, `CSI ? 5 h`) makes ncurses `flash()` work: Vim's
  `set vb`, readline's `bell-style visible`, Emacs's `visible-bell`.
- **Left and right margins** (DECLRMM `CSI ? 69 h` and DECSLRM `CSI Pl ; Pr s`), reported by
  DECRQSS. With the `xterm-ntilde` entry, tmux turns on its `margins` feature.
- **Rectangle and column editing.** Fill, copy and erase rectangles (DECFRA, DECCRA, DECERA), change
  their attributes (DECCARA, DECRARA, DECSACE), and insert, delete and shift columns (DECIC, DECDC,
  SL, SR). Protected characters (DECSCA) survive selective erase (DECSED, DECSERA). The rectangle
  checksum report (DECRQCRA), which terminal test suites use, is off by default because a program
  could use it to read back anything on the screen. `AllowRectangleChecksumReport` in the settings
  file turns it on; persistent sessions never answer it.
- **Reverse-wraparound** (`CSI ? 45 h`). With auto-wrap also on, Backspace and cursor-backward
  (`CSI Ps D`) at the left edge now return to the last column of the previous row when that row
  ended by a soft wrap, as in xterm. It is off by default, never crosses a hard line break, the top
  of the screen or a scrolling region's top margin, and is cleared by RIS and DECSTR.
- **Double-width and double-height lines** (DECDWL `ESC # 6`, DECDHL `ESC # 3` / `ESC # 4`,
  DECSWL `ESC # 5`). The cursor, selection, search highlights, links and mouse reports follow the
  doubled cells, and scrollback keeps the line size. A double-size line holds half the columns.
- **VS Code shell-integration marks.** OSC 633 `A` to `D` mark prompts, commands and output as
  OSC 133 `A` to `D` do, so a shell set up for VS Code gets the same command tracking. The other
  OSC 633 records are ignored.
- **More VT100.** The UK character set (`ESC ( A`, where `#` shows as `£`), and answers to
  DECREQTPARM (`CSI 0 x` / `CSI 1 x`) and DECID (`ESC Z`).
- **xterm's stacks and saved modes.** XTPUSHSGR and XTPOPSGR (`CSI # {` / `CSI # }`) save and
  restore text attributes, XTPUSHCOLORS, XTPOPCOLORS and XTREPORTCOLORS (`CSI # P` / `# Q` /
  `# R`) do the same for the palette, and XTSAVE and XTRESTORE (`CSI ? Pm s` / `CSI ? Pm r`) save
  and restore DEC private modes.
- **Blinking, overlined and bold text.** Blinking text (`SGR 5`) blinks, overline (`SGR 53`/`55`)
  is drawn, and bold text is drawn bold when it has an explicit RGB color too.
- **Programs can ask more.** XTGETTCAP answers for what Ntilde adds to `xterm-256color` (truecolor,
  underline styles and colors, synchronized output, cursor shapes, margins), as Neovim asks;
  DECRQSS reports the current SGR, cursor style and margins; `CSI 0 SP q` returns to your
  configured cursor; `CSI 18 t` reports the text area size; and tertiary DA (`CSI = c`) is answered.
- **More queries are answered:** colors through kitty's OSC 21 (query, set and reset) and rxvt's
  OSC 5 and OSC 105 special colors, which are stored and reported but not yet used for drawing;
  the cell size (OSC 1337 `ReportCellSize`, OSC 776 `;?`); the font size (OSC 7770, OSC 7777);
  iTerm2's feature report (OSC 1337 `RequestCapabilities`); and XTGETXRES for `termName`. The
  window and icon title reports (`CSI 21 t`, `CSI 20 t`) are off by default, as in xterm, because
  the answer is typed into the running program's input: `AllowTitleReport` in
  [the settings file](docs/user/settings.md#settings-with-no-page) turns them on.
- **An optional `xterm-ntilde` terminfo entry** tells programs that only read terminfo about the
  same extras. Ntilde still sets `TERM=xterm-256color`; install the entry and switch `TERM` where
  you want it. See
  [TERM and the `xterm-ntilde` entry](docs/user/terminal.md#term-and-the-xterm-ntilde-entry).
- **Clipboard requests from programs** (kitty's clipboard protocol, OSC 5522): a read from a program
  that names itself with a password can be allowed for the rest of the session, not just once; on
  Linux X11, programs can use the primary selection, which asks separately; on Windows, HTML and PNG
  reach other apps in their usual clipboard formats.

### Fixes

- **macOS: shells that couldn't find your user.** When the multiplexer outlived the macOS login it
  started in, its shells could fail to look up the current user (`whoami` printed `501` and `ssh`
  said `No user exists for uid 501`), and relaunching Ntilde didn't help. Ntilde now notices and
  offers to restart the multiplexer.
- **Exact RGB colors stay exact.** Five particular truecolor values were silently turned into
  palette colors and followed the theme.
- **The SSH connection editor's Port Forwards tab** is a labelled form (*Listen on*, *Forward to*)
  with a hint for each forward type, and Dynamic forwards no longer show a destination.
- **The oldest scrollback line is drawn.** Scrolled all the way back, the top row was blank until
  the history was long enough to start dropping lines.
- **The tab dropdown no longer shakes** or moves while it is open.
- Clearing the screen (`CSI 2 J`) no longer leaves the erased rows marked as wrapped, which made a
  later change of width join lines that were separate.
- Widening a pane no longer pushes padded columns (a `printf` table, say) to the right edge as if
  they were a right prompt, and a pane that grows keeps its cursor on the prompt row.
- Nerd Font glyphs show in tab titles and the vertical tab preview instead of boxes.
- RIS shows the cursor again and clears both screens; mode 1047 clears the alternate screen when a
  program leaves it, not when it enters; `CSI ? 3 J` no longer deletes scrollback; and `CSI 0 X`,
  `CSI 0 L` and `CSI 0 M` act on one character or line, as in xterm. `ESC - A` no longer replaces
  the G0 character set.
- A native SSH port forward no longer leaves a channel open when its connection closes.

The other changes in 0.14.0 are listed in its GitHub release notes.

## 0.13.0

0.13.0 puts the theme on every part of the app, ships the MCP server in every bundle, lets native
SSH tabs share one connection, adds focus mode, and brings Ntilde up to date with what modern TUIs
ask of a terminal: the full Kitty keyboard protocol, styled and colored underlines, runtime colors
and dark/light reporting.

### Themes

- **Themes reach every part of the app.** Settings, the Connection Manager, the tab strip and
  sidebar, dialogs, the command palette, toasts and everything inside a pane (search, the status
  bar, Command Assist, Remote Files) now follow the theme, live, and stay readable on light themes.
  A profile with its own theme colors its pane's overlays to match its terminal while the rest of
  the app keeps yours. See [Themes and fonts](docs/user/themes-and-fonts.md).
- **Minimum contrast.** Settings → Appearance → *Minimum contrast* (off by default) lightens or
  darkens terminal text that is too close to its background, keeping its hue: for themes whose
  colors clash with their own background, such as GitHub Light, where a prompt drawn on ANSI black
  was unreadable. See [Themes and fonts](docs/user/themes-and-fonts.md#minimum-contrast).
- **Selection, search and the cursor follow the theme.** The fixed blue selection and yellow search
  highlights are gone: they come from the theme, with the text drawn on top so it stays readable. A
  block cursor now shows the character under it.
- **Themes can set ten more colors**: selection, selected text, cursor text, search match, current
  match, accent and the four status colors. Leave them out and Ntilde derives them, so existing
  theme files work unchanged. The theme editor lists them under **Advanced colors**. Dracula,
  Catppuccin Mocha, Tokyo Night, Nord and both Solarized themes now use their upstream selection
  colors.
- **Theme import keeps more and works in more places.** Windows Terminal, iTerm2 and Alacritty
  imports carry selection, cursor-text and search colors. Alacritty imports read their colors at
  all (a quoted `#` color was cut off as a comment), and iTerm2 imports read correctly under
  comma-decimal locales.
- Built-in themes are refreshed on update, overwriting local edits to their files, as before. Save
  a customized built-in theme under a new name to keep it.

### Agents, SSH and the window

- **The MCP server ships with Ntilde.** Every bundle now includes `ntilde-mcp` (`ntilde-mcp.exe`
  on Windows), a native binary next to the app that needs no .NET and updates with it. Connect
  Claude Code with `claude mcp add ntilde -- ntilde-mcp`: the Windows installer, the `.deb`, the
  AUR package and Homebrew put it on `PATH`. Before this, agent access meant cloning and building
  the repository. See [Use with AI agents](README.md#use-with-ai-agents-mcp).
- **Connection multiplexing works with the native SSH backend.** With *Enable connection
  multiplexing* on, a profile's tabs and splits share one connection: the second tab opens at once,
  with no second login. Its port forwards are set up once, with the connection, so a second tab of a
  profile with forwards no longer fails on a port the first one holds. *ControlPersist (sec)* keeps
  the connection open that long after its last tab closes. Persistent tabs, *Remote Files*, path
  completion and SFTP transfers of the profile ride the same connection, so none of them logs in
  again either; with it, persistent tabs on such a profile now run its port forwards.
- **Focus mode.** `Ctrl+Shift+Enter` (`Cmd+Shift+Enter` on macOS), or *View: Toggle Focus Mode*,
  hides the tab strip or sidebar, the side panels and each pane's status bar and scrollbar, leaving
  the current tab's panes under one slim title strip. Every tab keeps running, splits and zoom stay
  as they were, and the same key puts everything back.
- **Keyboard-interactive servers ask for the password once.** On servers that take only
  keyboard-interactive (PAM, some Tailscale hosts), the native backend no longer shows a password
  window the server can never accept before the real prompt. A refused password gets one more
  window that is never filled from the vault, and ticking *remember* there replaces the stale
  saved password.
- **Old plaintext SSH passwords move to the OS credential store.** A settings file from an older
  version that still holds a profile password has it moved to the keyring on first start, checked,
  and only then removed from the file. If the move fails the file is left untouched and Ntilde says
  so at startup. Native SSH also wipes passwords and prompt answers from memory once used.
- **Links show where they go.** Hovering a link shows its target and *Ctrl+click to open*
  (*Cmd+click* on macOS), with hidden or look-alike characters made visible, and underlines the
  whole OSC 8 link, across rows, instead of one cell.
- **Search finds text across soft wraps**, highlighting each row of a wrapped match, and finds
  emoji and combining characters that have scrolled into scrollback.

### Terminal compatibility

- **The full Kitty keyboard protocol.** Programs can now ask for key repeat and release events,
  alternate keys, every key (including modifiers and keypad) and the text a key produces, on top of
  the disambiguation Ntilde already supported.
- **Styled and colored underlines.** Curly, dotted, dashed and double underlines (`SGR 4:1`–`4:5`,
  `SGR 21`) and underline colors (`SGR 58`/`59`), as Neovim and language servers use for
  diagnostics. They survive persistent sessions and recordings, and ANSI exports keep them.
- **Runtime colors.** Programs can change the palette and the foreground, background and cursor
  colors (OSC 4, 10–12, 17, 19, and their resets), and save and restore them with OSC 30001/30101.
- **Dark and light reporting.** Programs can ask whether the background is dark or light
  (`CSI ? 996 n`) and be told when it changes (mode 2031).
- **SIXEL scrolling.** Wide SIXEL images no longer cause extra wraps or overwrite text; DECSDM
  (mode 80) is supported, and images come back when a persistent session is reattached.
- **XTVERSION** (`CSI > q`) answers `Ntilde <version>`; **DECSTR** (`CSI ! p`) soft-resets the
  terminal; mode 1048 saves and restores the cursor; and a program's blinking or steady cursor
  is honored whatever the *Cursor blink* setting.
- **fish 4** commands are no longer marked twice, which had doubled long-command notifications,
  Fix mode runs and agents' `CommandFinished` events.

### Privacy and fixes

- **Recordings no longer contain what you type**, including passwords typed without echo. Program
  output is recorded as before, and older recordings still play their input.
- **Command Assist history hides credentials** passed as token or API-key flags and environment
  assignments. History saved before this version is not rewritten.
- A closed pane frees its glyph atlases at once; scrolling and heavy output redraw with less work;
  native SSH idles without polling.
- A `cmd.exe` profile's own `/k` or `/c` command runs again, and a fresh Windows install starts in
  PowerShell (7, else Windows PowerShell) instead of `cmd.exe`, the shell Ntilde already used
  whenever none was named.
- An agent's SSH or persistent-remote tab fails instead of raising a sign-in dialog, and an agent
  spawn with no profile named always picks a local one and checks the SSH allowlist.
- Legacy SCP transfers keep remote paths with spaces and special characters literal.

- **An agent's SSH session no longer opens a dialog over your shell.** When an agent opens a
  native SSH session and the server asks for something only you can give (a host key you have not
  trusted, a password Ntilde has none saved for, a key passphrase, a one-time code), the session ends
  instead of raising a host-key or password dialog that would take your keystrokes. The tab says
  what the server asked, and Enter there connects as you, with the usual dialogs; the agent is told
  why its session ended (`needsUser` in its session status) and carries on in that tab once you
  have signed in. Profiles that keep their sessions running on the remote host follow the same rule
  on either backend. To let agents in on their own, connect to the profile once yourself, trust its
  host key and save its password.
- **A pane whose shell exited comes back for agents.** After Enter restarts or reconnects it, an
  agent's session status starts over instead of staying `exited`.

The other changes in 0.13.0 are listed in its GitHub release notes.

## 0.12.0

### Persistent sessions and the multiplexer

Shells can now outlive Ntilde's window. They run in a background process, Ntilde's own
multiplexer, and come back when Ntilde starts again. The
[persistent sessions guide](docs/user/persistent-sessions.md) covers
it all.

- **Local shells can keep running** when the window closes, when Ntilde crashes and across an update.
  Reopening Ntilde reattaches every tab to its shell, screen and scrollback included. Settings →
  General → *Keep shells running when the window closes* switches it between *Keep running* and
  *Off*.
- **On by default** for local shells. A settings file without `SessionPersistence` - every install
  that never changed it - gets *Keep running*; one that says `"Off"` stays off. SSH tabs keep
  running only for the connections you opt in.
- **The first close asks** whether the shells keep running (*Keep running* or *Close them*, with
  *Don't ask again*). **Session: Quit and Close All Shells** in the command palette, or the link
  under the setting, ends every local shell and the multiplexer; remote shells keep running.
- **After a restart of the computer** the tabs start fresh shells where they were, without a
  warning.
- **Detach and attach.** **Pane: Detach** closes a pane and keeps its shell running.
  **Session: Attach to Session…** opens any running shell in a new tab - a detached one, one another
  window shows, or one on a remote host - and several windows can share a shell.
- **SSH tabs that survive network drops.** Tick *Keep remote sessions running (ntilde-mux)* on an SSH
  connection and install `ntilde-mux` on the host from the same tab of the connection editor. The
  tab's shell then runs on the host: it survives a dropped network, a sleeping laptop and a closed
  window. After a drop the tab reconnects by itself when it can sign in without you (your keys,
  your agent or a saved password), and otherwise waits for Enter. Hosts: Linux on x64 or arm64 with
  glibc 2.34 or newer, and macOS on Apple silicon. *Remote Files* and SFTP transfers work
  on these tabs (the sidebar with the native SSH backend); port forwards do not.
- **Updates keep your shells** when the new version can talk to the running multiplexer. On Windows
  it runs from its own copy in Ntilde's data folder for this. When it is from an older build, a
  notification offers **Restart multiplexer now**; when an update cannot keep it, Ntilde asks before
  it closes the shells.
- **Command line:** `ntilde mux ls [--all] [--json]`, `ntilde mux attach <id>` (shows a shell in any
  terminal; detach with Ctrl+\ then d), `ntilde mux kill <id>` and `ntilde mux kill-server [--force]`.
- **Windows console launcher.** `ntilde` typed in PowerShell or cmd now runs `ntilde.com`, which
  waits for a command-line mode and returns its exit code, and returns at once for a window. The
  installer adds Ntilde's folder to your user `PATH`.
- **Agents** (MCP, with *Agent access* on) also see the shells no window shows, marked windowless:
  they can read them, and with *Agent access (act)* type into and close them.

The other changes in 0.12.0 are listed in its GitHub release notes.
