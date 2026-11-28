import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { ambiguousId, circle, wrapId } from './unicode-width-rendering-contracts.mjs';
import { deriveRun, receiptFile, reportFile } from './unicode-width-rendering-owned.mjs';
import { boundsFor } from './unicode-rendering-pixels.mjs';
import { gradePixels } from './unicode-width-rendering-pixels.mjs';
import { buildPublication as rederiveEmoji } from './emoji-presentation-publication.mjs';
import { capturedUnicodeWidthRenderingSourceFiles, capturedUnicodeWidthRenderingSourcePolicy } from './owned-sources.mjs';
import { digest, focusedMeasurement, readJson, readManifest, withOwnedArchive, writeUnicodeReport } from './unicode-publication-inputs.mjs';
import { verifySources } from './unicode-rendering-publication.mjs';

const publication = fileURLToPath(new URL('../../docs/qa/terminfo/2026-11-28-unicode-width-rendering/', import.meta.url));
const manifestHash = 'f3df297a11976fa8f02c876d929eb7ecd402ac8df576bb3b2dbb718b351de7a1';
const kinds = ['baseline', 'fixed'];

export function withRenderingArchive(callback) {
    const manifest = readManifest(publication, manifestHash, assert.ok);
    assert.deepEqual(Object.keys(manifest.runs), kinds);
    const bytes = readFileSync(join(publication, 'oracle.json'));
    assert.equal(digest(bytes), manifest.oracleSha256);
    return withOwnedArchive(publication, manifest, (directory, pinned) => callback(directory, pinned, JSON.parse(bytes)));
}

function imageCellHash({ image, details }, { row, col, width }) {
    const bounds = boundsFor(details.grid, row, col, width);
    const rows = Array.from({ length: bounds.height }, (_, y) => {
        const start = ((bounds.y + y) * image.width + bounds.x) * 4;
        return image.pixels.subarray(start, start + bounds.width * 4);
    });
    return digest(Buffer.concat(rows));
}

function loadRun(directory, manifest, kind, oracle) {
    const root = join(directory, kind), run = deriveRun(root);
    assert.deepEqual(run.report, readJson(root, reportFile));
    assert.deepEqual(run.receipt, readJson(root, receiptFile));
    const collectorInputs = verifySources(root, run.context, capturedUnicodeWidthRenderingSourceFiles, capturedUnicodeWidthRenderingSourcePolicy);
    const measurement = focusedMeasurement(root, { ...manifest, measurement: manifest.runs[kind] },
        run.context, run.receipt, run.frames[0].screen, { mode: 'render', scale: 1, presentationTimeMs: 0 });
    const { grid, font, theme } = run.views.blank.details;
    const cursorAt = stage => run.report.cursors.find(item => item.stage === stage);
    const before = cursorAt('ambiguous-before'), after = cursorAt('ambiguous-target');
    return {
        measurement, grid, theme: { foregroundArgb: theme.foregroundArgb, backgroundArgb: theme.backgroundArgb },
        drawSourceSha256: run.context.sgrRgbInput2SourceSha256,
        outcomes: gradePixels(run.views, oracle, measurement.geometry),
        ambiguousWidth: after.row === before.row ? after.col - before.col : null,
        ambiguousCellSha256: imageCellHash(run.views['ambiguous-target'], circle),
        primary: { family: font.primaryFamily, streamSha256: font.primarySha256, collectionIndex: font.collectionIndex, tables: font.primaryTables },
        fallback: Object.fromEntries(['interior-target', 'parser-wrap-target', 'terminal-wrap-target'].map(stage =>
            [stage, run.views[stage].details.font.fallbackRuns])),
        cursors: run.report.cursors,
        captures: run.report.captures.map(({ stage, file, sha256 }) => ({ stage, file, sha256 })),
        collectorInputs,
    };
}

export function buildPublication() {
    // The emoji publication independently rebuilds both width/PTY reports and
    // the earlier combining/ZWJ pixel comparison before grading its own runs.
    const predecessor = rederiveEmoji();
    return withRenderingArchive((directory, manifest, oracle) => {
        const runs = Object.fromEntries(kinds.map(kind => [kind, loadRun(directory, manifest, kind, oracle)]));
        const { baseline, fixed } = runs;
        assert.notEqual(baseline.measurement.appRevision, fixed.measurement.appRevision);
        assert.notEqual(baseline.drawSourceSha256, fixed.drawSourceSha256);
        assert.ok(Date.parse(baseline.measurement.releasedAt) < Date.parse(fixed.measurement.startedAt));
        assert.deepEqual(baseline.measurement.geometry, fixed.measurement.geometry);
        for (const key of ['collectorInputs', 'grid', 'theme', 'primary', 'fallback', 'cursors', 'ambiguousWidth', 'ambiguousCellSha256'])
            assert.deepEqual(baseline[key], fixed[key]);
        for (const run of Object.values(runs)) delete run.collectorInputs;
        const predecessorPixels = Object.fromEntries(Object.entries(predecessor.runs.fixed.outcomes).map(([id, value]) => [id, value.outcome]));
        return {
            schemaVersion: 1, pinnedBundleSha256: manifest.pinnedBundleSha256, oracleSha256: manifest.oracleSha256,
            fonts: { primary: oracle.primary, fallback: oracle.fallback },
            predecessorVerdicts: predecessor.predecessorVerdicts, predecessorPixelVerdicts: { ...predecessor.predecessorPixelVerdicts, ...predecessorPixels },
            runs,
        };
    });
}

const code = value => '`' + value + '`';

export function renderReport(report) {
    const { baseline, fixed } = report.runs, { primary, fallback } = report.fonts;
    const wrap = fixed.outcomes[wrapId], circle = fixed.outcomes[ambiguousId], spill = baseline.outcomes[ambiguousId];
    const { rows, cols } = fixed.measurement.geometry;
    return [
        '# Unicode wide-wrap and ambiguous-width rendering', '',
        '| Exact specimen | Baseline pixels | Corrected pixels |',
        '| --- | --- | --- |',
        ...[[wrapId, '中 U+4E2D'], [ambiguousId, '● U+25CF']].map(([id, specimen]) => '| ' + code(id) + ' ' + specimen
            + ' | ' + baseline.outcomes[id].outcome + ' | ' + fixed.outcomes[id].outcome + ' |'),
        '',
        'The [five width results](../2026-11-25-unicode-width/report.md), [three boundary results](../2026-11-26-unicode-boundaries/report.md), '
            + '[combining and ZWJ pixels](../2026-11-28-unicode-rendering/report.md) and [flag and variation selector pixels](../2026-11-28-emoji-presentation/report.md) '
            + 'rederive from their original runs. The two new pixel observations cover already qualified IDs and leave the stock and Core counts unchanged.', '',
        '## Paired observations', '',
        'The parser setup seeded ' + cols + ' ASCII As and used CUP to clear pending wrap at the final column. The separate PTY setup seeded '
            + (cols - 1) + ' As and reached the final column without CUP. In both captures the write of ' + code('中') + ' left the seed row intact, stored a wide cell and '
            + 'continuation at the start of row 2, and returned ' + code('CSI 2;3R') + '. Both pairs had '
            + wrap.setups['parser-wrap-target'].previousRowFinalCellChanges + ' changed pixels in the previous row’s final two cells and '
            + wrap.setups['terminal-wrap-target'].changedPixelsOutsideCells + ' changed pixels anywhere outside the two destination cells. '
            + 'Their ' + wrap.control.glyph.inkBounds.width + ' × ' + wrap.control.glyph.inkBounds.height + ' pixels of ink matched the interior positive control exactly '
            + 'and the independent PingFang outline had ' + wrap.control.glyph.errorOverInk + ' error per unit of reference ink.', '',
        'In the guarded ' + code('L●X') + ' scene, the child CPR advanced from ' + code('CSI 6;5R') + ' to ' + code('CSI 6;6R')
            + '. The App stored ' + code('●') + ' in one physical cell with no continuation, with L and X independently present on either side. '
            + 'This profile uses ' + fixed.ambiguousWidth + ' column for this symbol. The pinned PTY callback accepts one or two. '
            + 'The corrected ink matched Menlo with ' + circle.glyph.errorOverInk + ' error per unit of reference ink. Both ASCII neighbor cells were pixel-identical before and after the write.', '',
        'The baseline painted ' + spill.neighbors.leftChangedPixels + ' antialiased pixels of the circle in the cell to its left. '
            + 'The App now clips direct geometric-symbol draws to their assigned cells. '
            + 'The focused App regression compares every pixel against the guard-only frame and checks visible ink inside the cell. '
            + 'The corrected capture preserves the circle’s in-cell pixels and removes the spill.', '',
        '## Fonts and reproduction', '',
        'The render collector verified ' + code(primary.postscript) + ' ' + code(primary.version) + ' for the circle and ASCII controls and '
            + code(fallback.family) + ' for all three CJK draws. The resolved primary stream hash was ' + code(fixed.primary.streamSha256) + '. '
            + 'The App reported the same name, cmap and GSUB digests as the pinned PingFang SC collection face in all three draws. '
            + 'The independent outlines use the ' + code(fallback.postscript) + ' instance of that face at weight 400. '
            + '[Collection hashes, table digests, glyph IDs and sampled outlines](oracle.json)', '',
        'Both disposable direct-local panes used ' + rows + ' rows × ' + cols + ' columns on ' + fixed.measurement.platform + ', Menlo at 26 DIP, '
            + fixed.grid.cellWidthPx + ' × ' + fixed.grid.cellHeightPx + ' pixel cells, scale 1, presentation time 0 ms and a hidden specimen cursor. '
            + 'The archive retains the PTY writes and replies, physical cells, all paired PNGs, source and binary fingerprints, resolved font evidence and verified cleanup. '
            + '[Owned runs](owned-run.zip) · [Machine-readable results](report.json)', '',
        'Run ' + code('node scripts/terminfo/unicode-width-rendering-publication.mjs --check') + ' for offline rederivation. '
            + 'To regenerate the reference on the pinned macOS system, run '
            + code('swift scripts/terminfo-unicode-width-rendering-oracle.swift --check docs/qa/terminfo/2026-11-28-unicode-width-rendering/oracle.json') + '.', '',
        'The baseline used App ' + code(baseline.measurement.appRevision) + ' and collector ' + code(baseline.measurement.scriptsRevision)
            + '. The corrected measurement used App ' + code(fixed.measurement.appRevision) + ' and collector ' + code(fixed.measurement.scriptsRevision)
            + '. Both retained the same collector inputs apart from the App draw source. To collect again, build the recorded App revision into an independent directory with '
            + code('scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar')
            + '. From the corresponding collector revision with prepared terminfo.dev dependencies, run '
            + code('node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+APP_SHA --scope unicode-width-rendering')
            + ' with Node 24+ on an awake macOS desktop. The runner takes and releases the shared desktop lock.', '',
    ].join('\n');
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
    const report = buildPublication();
    writeUnicodeReport(publication, report, renderReport(report), process.argv.includes('--check'), assert.ok);
}
