import { runFencedWorker } from './terminal-fence.mjs';
import { da, planFor, prefix } from './unicode-rendering-contracts.mjs';

await runFencedWorker({ da, planFor, prefix, label: 'Unicode rendering' });
