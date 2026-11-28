import { runFencedWorker } from './terminal-fence.mjs';
import { da, planFor, prefix } from './unicode-width-rendering-contracts.mjs';

await runFencedWorker({ da, planFor, prefix, label: 'Unicode width rendering' });
