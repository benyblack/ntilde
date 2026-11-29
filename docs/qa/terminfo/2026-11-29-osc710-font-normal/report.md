# OSC 710 normal font in Ntilde

The owned query graded **unsupported** and the setter graded **unsupported** in one disposable direct-local macOS pane. The combined effect graded **unsupported**.

rxvt-unicode dispatches OSC 710 after a semicolon and uses a sole question mark for the query. The setter takes an X11 font description such as `xft:Monaco`. BEL and ESC followed by backslash terminate the sequence. The query mirrors its terminator and can reply with an empty payload when font description reporting is disabled. [OSC dispatch](https://sources.debian.org/src/rxvt-unicode/9.31-3/src/command.C/#L7515) · [Normal-font handler](https://sources.debian.org/src/rxvt-unicode/9.31-3/src/command.C/#L7808)

Ntilde consumes OSC 710 without a font-service dispatch. The supported OSC 7770 control reads the current point size. [OSC dispatch](https://github.com/benyblack/ntilde/blob/38c524057c00d84e9a05eefe593abeb2745101e9/src/Ntilde.VT/AnsiParser.Osc.cs#L34-L147) · [Font-size replies](https://github.com/benyblack/ntilde/blob/38c524057c00d84e9a05eefe593abeb2745101e9/src/Ntilde.VT/AnsiParser.CellSizeReports.cs)

## Fenced exchanges

| Stage | Request (hex) | Reply (hex) | Observation |
| --- | --- | --- | --- |
| control-before | `1b5d373737303b3f07` | `1b5d373737303b313207` | passed |
| query-bel | `1b5d3731303b3f07` | 0 bytes | completed-silence |
| query-st | `1b5d3731303b3f1b5c` | 0 bytes | completed-silence |
| setter-bel | `1b5d3731303b7866743a4d6f6e61636f07` | 0 bytes | completed-silence |
| setter-st | `1b5d3731303b7866743a4d6f6e61636f1b5c` | 0 bytes | completed-silence |
| control-after | `1b5d373737303b3f07` | `1b5d373737303b313207` | passed |

The two OSC 7770 controls report the independently observed 12-point size. Every exchange completed its own paired DECRPM fence. The OSC 710 requests returned zero bytes, which is distinct from a framed empty description or a capture timeout.

## Font, geometry and restoration

| Stage | Saved family | Configured family | Resolved primary | Cell (DIP) | App and PTY grid | App client (DIP) |
| --- | --- | --- | --- | --- | --- | --- |
| bind | Menlo | Menlo | Menlo | 10 × 19 | 40 × 119 | 1200 × 800 |
| setter-bel | Menlo | Menlo | Menlo | 10 × 19 | 40 × 119 | 1200 × 800 |
| setter-st | Menlo | Menlo | Menlo | 10 × 19 | 40 × 119 | 1200 × 800 |
| finish | Menlo | Menlo | Menlo | 10 × 19 | 40 × 119 | 1200 × 800 |
| change | Monaco | Monaco | Monaco | 10 × 21.5 | 35 × 119 | 1200 × 800 |
| restore | Menlo | Menlo | Menlo | 10 × 19 | 40 × 119 | 1200 × 800 |

The renderer reported its configured family and the resolved normal face fingerprint. The font, cell metrics, App and kernel PTY grid, styled alternate-screen cells and cursor stayed unchanged across the OSC exchanges. The Settings font picker changed Menlo to Monaco in the same pane. The observer recorded a different resolved face fingerprint, taller cells, and fewer rows in the same window. The second Settings action restored the original family, fingerprint, cell metrics, geometry and prepared main-screen state. Settings preview advanced the monotonic history generation from 2 to 14. Teardown restored the original tty mode and removed the disposable fixture before releasing the shared desktop lease.

The frozen terminfo.dev 4.0.0 terminal callback performs no font operation and returns inconclusive with reason `insufficient-evidence`. It has no Termless callback. The historical stock grade remains inconclusive.

## Earlier attempts

- [Run a26d813730a1e3b90fb0b8f92b21f4e5](attempts/owned-n0iKJI.zip) retained an inconclusive font control or restoration and verified disposable teardown.
- [Run de23d81d020b52979c11ec4c8b7ace65](attempts/owned-s4tSvz.zip) retained an inconclusive font control or restoration and verified disposable teardown.
- [Run e2fadc751b555609f5a8b2dd35604bcf](attempts/owned-UiXvd8.zip) retained an inconclusive font control or restoration and verified disposable teardown.
- [Run eacc250acf692f850b9d134a34f7d441](attempts/owned-hvqVLz.zip) retained an inconclusive font control or restoration and verified disposable teardown.
- [Run cb4ff8cc512aae9af9b05d7570263c0a](attempts/owned-nUykf9.zip) retained an inconclusive font control or restoration and verified disposable teardown.
- [Run a048627b5034734fab93838f20a0be38](attempts/owned-16XNmx.zip) passed on earlier collector sources and was superseded by a new measurement.
- [Run 8895d3bfc40aa2207e63dfae0b8f753c](attempts/owned-sC5oGg.zip) passed on earlier collector sources and was superseded by a new measurement.

## Reproduce

Run `f2a6b152f9a4dad50ea3ec3f76c3e62b` used App `38c524057c00d84e9a05eefe593abeb2745101e9` and collector `38c524057c00d84e9a05eefe593abeb2745101e9`. The [receipt-bound archive](owned-run.zip) retains raw reply bytes, full state and renderer observations, settings, sources and verified cleanup. [Machine-readable results](report.json)

From the repository root with Node 24 and Python 3, rederive the publication offline.

~~~sh
node scripts/terminfo/osc710-publication.mjs --check
~~~

For a new run, build the selected App revision into a private sidecar and use the macOS desktop with Accessibility available to the collector.

~~~sh
scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar
node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+38c524057c00d84e9a05eefe593abeb2745101e9 --scope osc710-font-normal
~~~
