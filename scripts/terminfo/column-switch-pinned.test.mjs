import assert from 'node:assert/strict';
import { readFileSync, rmSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dclContracts } from './dcl-contracts.mjs';
import { dclRecordingContext, dclTerminalContext } from './dcl-collector.mjs';
import { adaptDclCollector } from './dcl-grading-collector.mjs';
import { adaptCollector } from './collector.mjs';
import { adaptGradingCollector } from './grading-collector.mjs';
import { layerChain } from './osc133-receipt.mjs';
import { testWithPinnedCollector } from './real-bundle-test.mjs';
import { buildColumnSwitchPublication } from './legacy-comparison/column-switch-publication.mjs';
import { withArchive } from './legacy-comparison/publication.mjs';

const directory = new URL('../../docs/qa/terminfo/2026-11-29-deccolm-switching/', import.meta.url);

testWithPinnedCollector('the unchanged pinned DECCOLM paths replay over the new owned PTY replies', async bundle => {
    let source = adaptGradingCollector(adaptCollector(readFileSync(bundle, 'utf8'), new URL('./ownership.mjs', import.meta.url).pathname));
    for (const [, adapt] of layerChain) source = adapt(source);
    const module = new URL('./deccolm-switching-replay.mjs', bundle);
    writeFileSync(module, adaptDclCollector(source));
    try {
        const pinned = await import(module.href);
        const { report } = buildColumnSwitchPublication();
        await withArchive(fileURLToPath(new URL(report.archive, directory)), async run => {
            const modes = key => Buffer.from(run.pinned[key].reply, 'hex').toString('ascii').match(/\x1b\[\?3;[0-4]\$y/g);
            const [contract] = dclContracts;
            const termlessContext = dclRecordingContext(contract, { replies: modes('termless') }, run.pinned.termless.pty[1]);
            const terminalContext = dclTerminalContext(contract, { replies: modes('terminal') });
            const id = contract.caseId;
            const { probeId: termlessId, ...termless } = pinned.ntildeRunDclTermless(id, termlessContext.context);
            const { probeId: terminalId, ...terminal } = await pinned.ntildeRunDclTerminal(id, terminalContext.context);
            assert.equal(termlessId, id);
            assert.equal(terminalId, id);
            assert.equal(termlessContext.callCount, termlessContext.expectedCalls);
            assert.equal(terminalContext.askedCount, 1);
            assert.deepEqual({ termless, terminal }, report.cases[0].pinned);
        });
    } finally { rmSync(module, { force: true }); }
});
