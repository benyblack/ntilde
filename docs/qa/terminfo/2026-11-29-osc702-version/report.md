# OSC 702 version query in Ntilde

Ntilde answers the explicit `OSC 702;?` request with its product name and version, using the same assembly version and build-metadata omission as XTVERSION. It mirrors BEL or ST. Bare OSC 702 and malformed parameters are consumed silently.

The rxvt-unicode 9.31 implementation dispatches OSC parameters after a semicolon and answers a sole question mark. Its reply mirrors the terminator and carries rxvt-unicode-specific product, resource and version fields. Ntilde uses its own XTVERSION identity payload. [rxvt-unicode dispatch and version handler](https://sources.debian.org/src/rxvt-unicode/9.31-3/src/command.C/#L7515)

| Request | Before implementation | After implementation | Owned result |
| --- | --- | --- | --- |
| `OSC 702 BEL` | 0 bytes (completed fence) | 0 bytes (completed fence) | unsupported |
| `OSC 702;? BEL` | 0 bytes (completed fence) | `OSC 702;Ntilde 0.14.0 BEL` | supported |
| `OSC 702;?;extra BEL` | 0 bytes (completed fence) | 0 bytes (completed fence) | rejection control passed |
| `OSC 702;? ST` | 0 bytes (completed fence) | `OSC 702;Ntilde 0.14.0 ST` | supported |

Each App revision used one disposable direct-local pane for all spellings. Every exchange completed an independent paired DECRPM fence. XTVERSION returned the exact assembly-derived version before the query series and again after the malformed query. The App snapshots preserved styled marker cells, a displaced cursor and the raw and displayed title across the queries. Cleanup restored the original grid, display title and tty modes, cleared the fixture OSC title to an empty value and removed the private fixture before releasing the desktop lease.

The unchanged terminfo.dev 4.0.0 probe sends `OSC 702 BEL` and accepts a complete OSC 702 reply with a nonempty payload terminated by BEL or ST. Its terminal callback used a dedicated bare exchange followed by the probe’s DA1 sentinel. Its Termless callback received the independently fenced bare exchange. Both replays returned inconclusive with reason `no-response`. The historical stock outcome is inconclusive. Fresh stock was unmeasured.

The explicit reply was newly implemented and measured. Completed silence for the bare request was newly reverified. [Frozen Legacy report](../2026-11-28-legacy/report.md) · [Legacy v2](../2026-11-28-legacy/report-v2.md) · [Retained exact-query witness](../2026-11-05-query-observations.md)

## Reproduce

The before App revision was `7a33837d22b7b44e9d56ea9c2dbb46ee0262fe60` and the after App revision was `7e19ea5fd6e89e78adec5671db31188d3e66abd0`. The collector revision for both runs was `9b20e1787f5197c6fdb5f0780c6f1633aac5d179`. The [before archive](before/owned-run.zip) and [after archive](owned-run.zip) retain the exact requests, replies, order, count, nonce fences, snapshots, source inputs, assembly metadata and cleanup proof. [Machine-readable results](report.json)

An earlier pair used the same App builds and produced the same verdicts. Both runs were repeated after code analysis changes to the collector. [Earlier before archive](https://github.com/benyblack/ntilde/blob/be50d1dd2a29dfaafd6a0aabc610864bc66e01ac/docs/qa/terminfo/2026-11-29-osc702-version/before/owned-run.zip) · [Earlier after archive](https://github.com/benyblack/ntilde/blob/be50d1dd2a29dfaafd6a0aabc610864bc66e01ac/docs/qa/terminfo/2026-11-29-osc702-version/owned-run.zip)

From the repository root with Node 24 and Python 3, rederive the retained evidence and the Legacy reports.

~~~sh
node scripts/terminfo/osc702-publication.mjs --check
node scripts/terminfo-legacy-baseline.mjs --check --v2 --rederive
~~~

For a fresh run, build the selected App revision into a private sidecar and run the collector from a checkout with the OSC 702 scope. Substitute the selected App SHA for APP_SHA.

~~~sh
scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar
node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+APP_SHA --scope osc702-version
~~~
