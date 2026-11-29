import assert from 'node:assert/strict';
import { readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { deriveRun, receiptFile, verifyReceipt } from './decsscls-owned.mjs';
import { buildPublication, publication, publish, verifyPinnedAbsence } from './decsscls-publication.mjs';
import { readJson, withOwnedArchive } from './unicode-publication-inputs.mjs';

test('rederive the published frames, visibility times, controls, cleanup and pinned absence', () => {
    publish(true);
    const { report } = buildPublication();
    const [item] = report.cases;
    assert.equal(item.caseId, 'modes.decsscls');
    assert.deepEqual(verifyPinnedAbsence(), item.stock);
    assert.equal(item.stock.historical, null);
    assert.deepEqual(item.pinned.notTested, { reason: 'no-registration' });
    assert.equal(item.contractResult.outcome, 'unsupported');
    assert.equal(report.measurement.geometry.rows >= 15, true);
    assert.equal(report.capture.frames > report.capture.callbacks / 2, true);
    assert.ok(report.attempts.filter(attempt => attempt.kind === 'rejected').length >= 2
        && report.attempts.every(attempt => attempt.reasons.length));
    const observed = item.contractResult.observations;
    assert.deepEqual(observed.map(row => row.ps), [null, 9, 0, 4, null, null]);
    assert.deepEqual(observed.map(row => row.distinctFrames), [1, 1, 1, 1, 12, 12]);
    assert.ok(observed.every(row => row.firstMs.length === 12 && row.firstMs.every(Number.isFinite)));
    assert.ok(observed.slice(-2).every(row => row.paced));
    assert.ok(observed.every(row => row.writeStartMs <= row.writeEndMs && row.writeEndMs <= row.fenceMs));
});

test('the underlying receipt refuses altered setup, stale timing, missing rows and failed cleanup', () => {
    withOwnedArchive(publication, readJson(publication, 'manifest.json'), directory => {
        const file = 'presentation-actions.jsonl';
        const replace = (name, make) => {
            const path = join(directory, name), original = readFileSync(path);
            writeFileSync(path, make(original.toString()));
            return () => writeFileSync(path, original);
        };
        const changes = [
            [file, text => text.replace('0 p"', '0p"'), /setup or restoration bytes differ/],
            [file, text => text.replace('ROW-12', 'ROW-11'), /missing, duplicated or out of order/],
            ['presentation/native-frames.jsonl', text => text.replace(/"displayMs":\d+(\.\d+)?/, '"displayMs":1'), /presentation time/],
            ['presentation/native-frames.jsonl', text => {
                const records = text.trimEnd().split('\n').map(line => JSON.parse(line));
                const duringTrials = records.find(record => record.callbackMs > records[0].callbackMs + 2000);
                duringTrials.status = 3;
                return records.map(record => JSON.stringify(record)).join('\n') + '\n';
            }, /native stream was interrupted/],
            ['ownership-proof.json', text => text.replace('"completed": true', '"completed": false'), /cleanup did not verify/],
        ];
        for (const [name, make, expected] of changes) {
            const undo = replace(name, make);
            assert.throws(() => deriveRun(directory), expected);
            undo();
        }
        const receipt = verifyReceipt(directory).receipt;
        const undo = replace(receiptFile, text => text.replace(receipt.runId, '0'.repeat(32)));
        assert.throws(() => verifyReceipt(directory), /receipt binding differs/);
        undo();
        const image = Object.keys(receipt.files).find(name => name.endsWith('.png'));
        rmSync(join(directory, image));
        assert.throws(() => deriveRun(directory), /ENOENT/);
    });
});
