# Pi question demo for Agent Inbox

Run this demo on the SSH host with Pi 1.7.0 and [program resume](../../docs/PROGRAM_RESUME.md) enabled. Use a Pi conversation that already has a saved message.

On the SSH host, place `ntilde-inbox.js` in `~/.pi/agent/extensions/`. Keep `inbox-resume-preload.mjs` next to the demo launcher. Name the launcher `pi` and use its absolute path in the mux resume rule for `["--session", "{uuid}"]`.

```sh
#!/bin/sh
exec node --import /path/to/inbox-resume-preload.mjs /path/to/installed/pi/cli.js "$@"
```

In the persistent SSH pane, launch that wrapper with `--session <uuid>`. Pi can publish a question using the `ntilde_ask_user` tool. To try the flow without model credentials, type `/ntilde-ask Is the demo ready?` instead.

Enable **Agent access (observe)** in ntilde and save the persistent SSH pane in a workspace. After restarting the app and daemon, open Agent Inbox and select the question to focus the resumed Pi pane. Type the answer as regular Pi input. For an answer that starts with `/`, such as a path, use `/ntilde-answer /path/to/project`. Pi records the answer in the same conversation and clears the Inbox item. The answer is available to the next model turn. Each conversation branch supports one unanswered question.

Run the extension tests with `node --test examples/pi/ntilde-inbox.test.mjs`.
