import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test } from 'node:test';
import { deriveRun } from './osc710-owned.mjs';
import { buildPublication, publication, renderReport, replayPinned, withRun } from './osc710-publication.mjs';

test('the frozen OSC 710 terminal callback makes no terminal operation', async () => {
    const { terminal, termless } = await replayPinned();
    assert.equal(termless, null);
    assert.equal(terminal.observation.outcome, 'inconclusive');
    assert.equal(terminal.observation.reason, 'insufficient-evidence');
});

test('retained OSC 710 rows and receipt rederive every published view', async () => {
    const { report, summary } = await buildPublication();
    assert.deepEqual(report.cases.map(row => [row.pinned.observation.outcome, row.contractResult.query, row.contractResult.setter,
        row.contractResult.outcome, row.stock.historical, row.stock.fresh]),
    [['inconclusive', 'unsupported', 'unsupported', 'unsupported', 'inconclusive', null]]);
    for (const [file, expected] of [['report.json', JSON.stringify(report, null, 2) + '\n'],
        ['summary.json', JSON.stringify(summary, null, 2) + '\n'], ['report.md', renderReport(report)]]) {
        assert.equal(readFileSync(join(publication, file), 'utf8').replaceAll('\r\n', '\n'), expected);
    }
});

test('receipt rederivation refuses a different frame, kernel grid, font or retained render', () => {
    withRun(directory => {
        const { frames } = deriveRun(directory);
        const journal = join(directory, 'osc710-frames.jsonl');
        const original = readFileSync(journal);
        const changeFrame = (kind, edit, expected) => {
            const changed = structuredClone(frames);
            edit(changed.find(frame => frame.stage === kind));
            writeFileSync(journal, changed.map(frame => JSON.stringify(frame)).join('\n') + '\n');
            try { assert.throws(() => deriveRun(directory), expected); }
            finally { writeFileSync(journal, original); }
        };
        changeFrame('query-bel', frame => { frame.requestBytes = '\x1b]710;?\x1b\\'; }, /exchange request/);
        changeFrame('setter-st', frame => { frame.paneId = 'foreign pane'; }, /wrong pane/);
        changeFrame('setter-bel', frame => {
            frame.settledOwnership.terminalOutput.description = frame.settledOwnership.terminalOutput.description.replace('119 columns', '118 columns');
        }, /geometry|size|columns/i);
        changeFrame('restore', frame => { frame.pixel.renderDetails.font.primarySha256 = 'b'.repeat(64); }, /baseline was not restored/);
        const image = join(directory, frames[0].pixel.file);
        writeFileSync(image, 'replaced image');
        assert.throws(() => deriveRun(directory), /controlled pixel capture/);
    });
});
