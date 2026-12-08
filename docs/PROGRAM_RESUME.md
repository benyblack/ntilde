# Program resume in ntilde-mux

The standalone daemon on macOS and Linux can reopen a supported program in its existing terminal
session after a daemon restart, including when that terminal is detached. The program saves its own
state and tells the daemon which session to reopen using the
[OSC 7577 Program Resume Protocol](https://www.superlogical.com/rex/docs/build/program-resume).

## Enable program resume

Create `<mux-root>/mux/program-resume.json` on the machine that runs `ntilde-mux`. The mux root
is the directory containing the daemon's `mux/` directory. If `NTILDE_MUX_ROOT` is set, use that
directory. To locate an existing root, find the `mux/` directory containing
`mux-endpoint.json`. For a new root, create its `mux/` directory with mode `0700`.

For example, Pi 1.7.0 and later can report `pi --session <uuid>` for an interactive session with
saved state. Add a rule like this and replace the executable path with the output of `command -v pi`
on that machine.

```json
{
  "Programs": [
    {
      "Executable": "/opt/homebrew/bin/pi",
      "Arguments": ["--session", "{uuid}"]
    }
  ]
}
```

Restart the daemon to load the rules and start a new terminal session. Start Pi in that terminal
and open a saved conversation, or use Pi until it has saved the current conversation. Now you can
detach the terminal, restart the daemon, and reattach to that same entry in the mux session list.
Pi reopens the saved conversation in its reported working directory.

Every rule specifies an absolute executable and an exact argument list with one `{uuid}`
placeholder. Fixed arguments can contain ASCII letters, digits, and `_.,/=-`. If Pi reports extra
flags for its profile or tool restrictions, the rule must include those exact arguments in order.
Other programs can use the same mechanism if they emit an authenticated OSC 7577 report and accept
a UUID when reopening state.

## Restart behavior

- The daemon accepts reports from live processes in the reporting pseudo-terminal and checkpoints
  them on its regular snapshot tick. A normal program exit or an authenticated clear removes that
  process's resume record. The daemon saves a final checkpoint before a graceful stop.
- The snapshot stores the rule identifier, program session UUID, and working directory. When
  starting, the daemon checks the rule again and consumes the saved request before launching the
  program. Later restarts use a new report from the resumed process.
- A missing rule, unavailable working directory, or launch error opens a fresh login shell with the
  same mux session ID. The daemon runs a resumed program directly as the terminal's child, using
  the daemon's environment. When that child exits, its terminal session ends.
- Program resume is off until rules are configured and is unavailable for elevated daemons.
