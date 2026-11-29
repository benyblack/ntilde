import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { buildPublication, publication, publish, replayAudioProbe } from './osc-audio-publication.mjs';
import { verifyReceipt } from './osc-audio-owned.mjs';
import { readJson, withOwnedArchive } from './unicode-publication-inputs.mjs';

test('the archived receipt, exact frozen callback and public views rederive', async () => {
    await publish(true);
    const { report } = await buildPublication();
    const [result] = report.cases;
    assert.equal(result.caseId, 'extensions.osc440-audio');
    assert.equal(result.pinned.observation.outcome, 'inconclusive');
    assert.equal(result.termless, null);
    assert.equal(result.stock.historical, 'inconclusive');
    assert.equal(result.contractResult.outcome, 'unsupported');
    assert.deepEqual(result.contractResult.controls, { before: true, after: true });
    assert.ok(result.contractResult.observationAfterFenceMs >= 10000);
    const writes = report.delivery.writesHex.map(hex => Buffer.from(hex, 'hex').toString('ascii'));
    await assert.rejects(replayAudioProbe({
        writes: [writes[0], writes[1].replace('bell', 'beep')],
        query: Buffer.from(report.delivery.queryHex, 'hex').toString('ascii'),
        sample: { hex: report.delivery.replyHex },
    }), /exact pinned write order/);
});

test('audio evidence changed without a fresh receipt is refused', () => {
    const manifest = readJson(publication, 'manifest.json');
    withOwnedArchive(publication, manifest, dir => {
        verifyReceipt(dir);
        const capture = join(dir, 'audio-capture.json');
        const original = readFileSync(capture);
        writeFileSync(capture, Buffer.concat([original, Buffer.from(' ')]));
        assert.throws(() => verifyReceipt(dir), /receipt binding differs/);
        writeFileSync(capture, original);

        const wav = join(dir, 'bell.wav');
        const bytes = readFileSync(wav);
        bytes[bytes.length - 1] ^= 1;
        writeFileSync(wav, bytes);
        assert.throws(() => verifyReceipt(dir), /fixture WAV differs/);
    });
});
