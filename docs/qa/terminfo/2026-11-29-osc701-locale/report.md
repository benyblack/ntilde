# OSC 701 locale in the direct-local macOS App

| Criterion | Verdict | Observation |
| --- | --- | --- |
| Owned locale query | unsupported | Both requests completed their fences with zero OSC 701 reply bytes. |
| Owned locale setter | unsupported | The pane decoded `c3a9` as `é` before and `é` after the alternate-locale request. |
| Pinned terminal and Termless callbacks | inconclusive / inconclusive | Both callbacks returned `no-response`. The pinned registration grades only the query. |
| Historical stock | inconclusive | November 9 baseline. Fresh stock is unmeasured. |

rxvt-unicode 9.31 accepts `OSC 701;?` and mirrors the request terminator. With locale disclosure disabled, it returns a complete OSC 701 frame with an empty payload. A locale argument changes its decoder locale and updates tty UTF-8 mode and X locale handling. Its PTY reader decodes multibyte input with `mbrtowc`. [rxvt-unicode manual](https://man.archlinux.org/man/extra/rxvt-unicode/urxvt.7.en) · [rxvt-unicode implementation](https://sources.debian.org/src/rxvt-unicode/9.31-3/src/command.C/)

The pinned terminfo.dev 4.0.0 registration sends `1b5d3730313b3f07` (OSC 701;? BEL) and accepts a nonempty ASCII locale token in a complete BEL- or ST-terminated frame. The terminal path added the probe’s DA1 sentinel. A second, independently fenced write of the same OSC supplied the isolated bytes for the Termless callback replay. XTVERSION returned the App’s version before and after the series. The retained exact-query witness also recorded completed silence for these OSC bytes. [Earlier witness](../2026-11-05-query-observations.md)

For the setter, macOS `locale charmap` verified both `en_US.UTF-8` and `en_US.ISO8859-1`. System `iconv` independently decoded the exact specimen to `é` under UTF-8 and `Ã©` under ISO-8859-1. In the disposable pane, `ESC % @` selected the existing Latin-1 decoder. The exact original bytes then produced `Ã©` in the App’s stored cells. `RIS` restored automatic coding before the OSC trials. Separate fenced writes of the same specimen populated the before, after and restoration rows. The setter and restore requests each completed their own fence. [Coding selector](https://github.com/benyblack/ntilde/blob/559201f44a00f2804dec041cdb2fe04935c2ebb7/src/Ntilde.VT/AnsiParser.cs#L809) · [Reset](https://github.com/benyblack/ntilde/blob/559201f44a00f2804dec041cdb2fe04935c2ebb7/src/Ntilde.VT/AnsiParser.Reset.cs#L50)

The final specimen decoded as `é` after the UTF-8 restore request. The reset advanced the empty history’s generation from 2 to 4, which stayed stable through the remaining stages. The grid, other pane metadata and original tty modes matched their initial values after leaving the alternate screen. The worker, private fixture and App were cleaned up before the desktop lease was released. The observed policy consumes OSC 701 silently and keeps the original decoding. [OSC dispatch](https://github.com/benyblack/ntilde/blob/559201f44a00f2804dec041cdb2fe04935c2ebb7/src/Ntilde.VT/AnsiParser.Osc.cs#L45) · [UTF-8 decoder](https://github.com/benyblack/ntilde/blob/559201f44a00f2804dec041cdb2fe04935c2ebb7/src/Ntilde.VT/AnsiParser.OutputBytes.cs#L67)

## Reproduce

Run `0ad3ac92f61b18f0593d2cdb8d601372` used App `559201f44a00f2804dec041cdb2fe04935c2ebb7` and collector `0dcfe7f4f0bbe75c48c0d437e210eae9802fb4ad` on macOS 27.0.1 (26A434), arm64. The retained archive includes request bytes, reply bytes, nonce fences, App snapshots, independent decode controls and cleanup proof. [Owned archive](owned-run.zip) · [Machine-readable result](report.json)

- Superseded by the same-byte pane decoder control. The independent iconv control was written to the pane after transcoding to UTF-8. [Earlier archive](attempt-pretranscoded.zip)
- Aborted before OSC 701. The reset advanced the history generation from 2 to 4, which the initial exact-metadata check rejected. Cleanup and lease release passed. [Earlier archive](attempt-reset-generation.zip)
- This run established the same query and setter outcomes with the in-pane decoder control. The measurement was repeated after SonarCloud-driven collector changes. [Earlier archive](attempt-a1daecbabef518a0f853ab38b090c3c6.zip)

From the repository root with Node 24 and Python 3, rederive the retained qualification offline.

~~~sh
node scripts/terminfo/osc701-publication.mjs --check
~~~

For a fresh desktop run, build the selected App revision into a private sidecar and use a checkout with the OSC 701 scope. The owned runner acquires the shared desktop lock before any App launch.

~~~sh
scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar
node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+559201f44a00f2804dec041cdb2fe04935c2ebb7 --scope osc701-locale
~~~
