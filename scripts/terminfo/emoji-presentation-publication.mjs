import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { specimens } from './emoji-presentation-contracts.mjs';
import { deriveRun, receiptFile, reportFile } from './emoji-presentation-owned.mjs';
import { gradePixels } from './emoji-presentation-pixels.mjs';
import { capturedEmojiPresentationSourceFiles, capturedEmojiPresentationSourcePolicy } from './owned-sources.mjs';
import { digest, focusedMeasurement, readJson, readManifest, withOwnedArchive, writeUnicodeReport } from './unicode-publication-inputs.mjs';
import { buildPublication as rederiveUnicodeRendering, verifySources } from './unicode-rendering-publication.mjs';

const publication = fileURLToPath(new URL('../../docs/qa/terminfo/2026-11-28-emoji-presentation/', import.meta.url));
const manifestHash = '4bcf0b48966cbc26e0e5fc120230ddeeefdf40547f799714d38b00b47133ed14';
const kinds = ['baseline', 'fixed'];

export function withPresentationArchive(callback) {
    const manifest = readManifest(publication, manifestHash, assert.ok);
    assert.deepEqual(Object.keys(manifest.runs), kinds);
    const bytes = readFileSync(join(publication, 'oracle.json'));
    assert.equal(digest(bytes), manifest.oracleSha256);
    return withOwnedArchive(publication, manifest, (directory, pinned) => callback(directory, pinned, JSON.parse(bytes)));
}

function loadRun(directory, manifest, kind, oracle) {
    const root = join(directory, kind), run = deriveRun(root);
    assert.deepEqual(run.report, readJson(root, reportFile));
    assert.deepEqual(run.receipt, readJson(root, receiptFile));
    const collectorInputs = verifySources(root, run.context, capturedEmojiPresentationSourceFiles, capturedEmojiPresentationSourcePolicy);
    const measurement = focusedMeasurement(root, { ...manifest, measurement: manifest.runs[kind] },
        run.context, run.receipt, run.frames[0].screen, { mode: 'render', scale: 1, presentationTimeMs: 0 });
    const { grid, font } = run.views.blank.details;
    return {
        measurement, grid, drawSourceSha256: run.context.sgrRgbInput2SourceSha256, ...gradePixels(run.views, oracle),
        primary: { family: font.primaryFamily, streamSha256: font.primarySha256, collectionIndex: font.collectionIndex, tables: font.primaryTables },
        cursors: run.report.cursors,
        captures: run.report.captures.map(({ stage, file, sha256 }) => ({ stage, file, sha256 })),
        collectorInputs,
    };
}

export function buildPublication() {
    // PR #1133 independently rederives the original widths and boundaries
    // before grading its combining and ZWJ evidence.
    const predecessor = rederiveUnicodeRendering();
    const previousPixels = Object.fromEntries(Object.entries(predecessor.runs.fixed.outcomes).map(([id, value]) => [id, value.outcome]));
    assert.deepEqual(Object.values(previousPixels), ['supported', 'supported']);
    return withPresentationArchive((directory, manifest, oracle) => {
        const runs = Object.fromEntries(kinds.map(kind => [kind, loadRun(directory, manifest, kind, oracle)]));
        assert.notEqual(runs.baseline.measurement.appRevision, runs.fixed.measurement.appRevision);
        assert.notEqual(runs.baseline.drawSourceSha256, runs.fixed.drawSourceSha256);
        assert.equal(runs.baseline.measurement.scriptsRevision, runs.fixed.measurement.scriptsRevision);
        assert.ok(Date.parse(runs.baseline.measurement.releasedAt) < Date.parse(runs.fixed.measurement.startedAt));
        for (const key of ['collectorInputs', 'grid', 'primary', 'cursors']) assert.deepEqual(runs.baseline[key], runs.fixed[key]);
        for (const run of Object.values(runs)) delete run.collectorInputs;
        return {
            schemaVersion: 1, pinnedBundleSha256: manifest.pinnedBundleSha256, oracleSha256: manifest.oracleSha256,
            fonts: { primary: oracle.primary, fallback: oracle.fallback }, predecessorVerdicts: predecessor.predecessorVerdicts,
            predecessorPixelVerdicts: previousPixels, runs,
        };
    });
}

const code = value => '`' + value + '`';
const faceText = face => face.family + ' ' + face.style + ' ' + code(face.version) + ' (' + code(face.postscript) + ')';

export function renderReport(report) {
    const { baseline, fixed } = report.runs, { primary, fallback } = report.fonts;
    const { us, vs16, bare, vs15, canada, indicatorU, indicatorS, party } = fixed.specimens;
    const cases = [specimens.us, specimens.vs16];
    return [
        '# Emoji flag and presentation rendering', '',
        '| Exact fixture | Initial pixel verdict | Corrected pixel verdict |',
        '| --- | --- | --- |',
        ...cases.map(({ id, text }) => '| ' + code(id) + ' ' + code(text) + ' | ' + baseline.outcomes[id].outcome
            + ' | ' + fixed.outcomes[id].outcome + ' |'),
        '',
        'The earlier [five Unicode width cases](../2026-11-25-unicode-width/report.md) and [three boundary cases](../2026-11-26-unicode-boundaries/report.md) rederive as eight supported PTY and stored-cell results. '
            + 'The two [combining and ZWJ pixel verdicts](../2026-11-28-unicode-rendering/report.md) also rederive. The two pixel verdicts above add appearance evidence to already qualified benchmark IDs.',
        '',
        '## Faces and controls', '',
        'The primary face was ' + faceText(primary) + ' at 26 DIP. Its collection SHA-256 was ' + code(primary.collectionSha256)
            + ' and its App-resolved stream SHA-256 was ' + code(fixed.primary.streamSha256) + '.',
        '',
        'The fallback was ' + faceText(fallback) + '. Its collection SHA-256 was ' + code(fallback.collectionSha256)
            + '. The actual face matched the pinned name, cmap, glyf and morx tables in both flag captures, both standalone regional indicators, the VS16 smiley and the party-popper control. '
            + 'Bare U+263A and corrected VS15 used the pinned primary. [Font identities, HarfBuzz shapes, outline masks and 26 ppem bitmap signatures](oracle.json)',
        '',
        '| Specimen | Resolved face | Independent reference | Color or outline error per reference ink | Guard pixels changed |',
        '| --- | --- | --- | --- | --- |',
        ...[
            ['🇺🇸 U+1F1FA U+1F1F8', us, 'US bitmap, glyph 608'],
            ['🇨🇦 U+1F1E8 U+1F1E6', canada, 'Canada bitmap, glyph 413'],
            ['Standalone U+1F1FA', indicatorU, 'U outline, glyph 36'],
            ['Standalone U+1F1F8', indicatorS, 'S outline, glyph 34'],
            ['Bare U+263A', bare, 'Smiley outline, glyph 2542'],
            ['U+263A U+FE0E (VS15)', vs15, 'Smiley outline, glyph 2542'],
            ['U+263A U+FE0F (VS16)', vs16, 'Smiley bitmap, glyph 214'],
            ['🎉 U+1F389', party, 'Party-popper bitmap, glyph 783'],
        ].map(([label, observation, reference]) => '| ' + label + ' | ' + report.fonts[observation.face].family + ' | ' + reference
            + ' | ' + observation.match.errorOverInk + ' | ' + observation.changedPixelsOutsideCells + ' |'),
        '',
        'HarfBuzz produced one US flag glyph from the exact pair. Each standalone regional indicator has its own outline and no bitmap in the pinned fallback. '
            + 'The outline controls are compared by ink origin because the baseline belongs to the primary grid face. The flag bitmap had '
            + us.match.box.width + ' × ' + us.match.box.height + ' pixels of ink and its nearest alternative had '
            + us.match.alternativeOverInk + ' error per unit of reference ink.',
        '',
        'The US flag and VS16 target captures were byte-identical across the two runs. The bare smiley was observed as ' + bare.presentation + '. VS16 matched the pinned color smiley with '
            + vs16.match.box.width + ' × ' + vs16.match.box.height + ' pixels of ink. '
            + 'The initial VS15 control selected ' + code(baseline.specimens.vs15.fallbackRuns[0].family)
            + ' and showed a missing-glyph box. That face was outside the reference pins, so the initial VS16 batch verdict is inconclusive despite its matching specimen. '
            + 'The App now uses the base symbol for fallback lookup when VS15 is present and shapes that cell in its own run. '
            + 'The corrected VS15 capture matches the bare Menlo outline. When the primary lacks the base glyph, the renderer prefers a covering text face and caches that choice separately. '
            + 'App regressions compare the two orders of the smiley next to the party popper and the two cache orders for text and ordinary emoji fallback.',
        '',
        '## Measurement and reproduction', '',
        'The disposable direct-local pane ran on ' + fixed.measurement.platform + ' with ' + fixed.measurement.geometry.rows + ' rows and '
            + fixed.measurement.geometry.cols + ' columns, ' + fixed.grid.cellWidthPx + ' × ' + fixed.grid.cellHeightPx
            + ' pixel cells, scale 1 and presentation time 0 ms. Complex shaping was enabled and the specimen cursor was hidden. '
            + 'Each target occupied two stored cells including the continuation, and the child returned ' + code('CSI 3;6R')
            + ' for both targets. Repeated captures matched, including the neighboring ASCII guard cells and the rest of the pane. '
            + 'The run receipts bind the PTY bytes, child CPR, stored cells, PNGs, App identities and desktop lease cleanup. '
            + 'A pre-capture attempt failed to start the App render timer and released its lease before the completed runs. '
            + 'These observations cover the measured offscreen path and the pinned macOS faces at this size. [Retained runs](owned-run.zip) · [Machine-readable results](report.json)',
        '',
        'Run ' + code('node scripts/terminfo/emoji-presentation-publication.mjs --check') + ' for offline rederivation. '
            + 'Run ' + code('python scripts/terminfo-unicode-rendering-oracle.py --emoji-presentation --check docs/qa/terminfo/2026-11-28-emoji-presentation/oracle.json')
            + ' on a machine with the pinned system collections, fontTools ' + code('4.61.1') + ', uharfbuzz ' + code('0.53.3') + ' and Pillow ' + code('12.0.0') + ' to regenerate the oracle.',
        '',
        'The measured App revisions were ' + code(baseline.measurement.appRevision) + ' and ' + code(fixed.measurement.appRevision)
            + '. Build each into its own private directory using ' + code('scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar')
            + '. Use collector scripts from ' + code(fixed.measurement.scriptsRevision)
            + '. For the baseline collection, use a disposable collector checkout with ' + code('src/Ntilde.App/Shell/TerminalDrawOperation.cs')
            + ' restored from the baseline App revision so the captured draw source corresponds to that build. Run '
            + code('node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+APP_SHA --scope emoji-presentation')
            + ' with Node 24+ on an awake macOS desktop. The launcher takes and releases the shared desktop lock.', '',
    ].join('\n');
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
    const report = buildPublication();
    writeUnicodeReport(publication, report, renderReport(report), process.argv.includes('--check'), assert.ok);
}
