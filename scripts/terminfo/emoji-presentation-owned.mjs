import { contract } from './emoji-presentation-contracts.mjs';
import { Collection as RenderingCollection, completeReceipt as complete, deriveRun as derive } from './unicode-rendering-owned.mjs';

export { prefix, scope } from './emoji-presentation-contracts.mjs';
export { imageOwnership, prepareSettings, reportFile, receiptFile } from './unicode-rendering-owned.mjs';
export const workerFile = 'emoji-presentation-worker.mjs';

export class Collection extends RenderingCollection {
    constructor(run) {
        super(run, contract);
    }
}

export const deriveRun = output => derive(output, contract);
export const completeReceipt = (output, scratch) => complete(output, scratch, contract);
