import { runFencedWorker } from './terminal-fence.mjs';
import { da, planFor, prefix } from './emoji-presentation-contracts.mjs';

await runFencedWorker({ da, planFor, prefix, label: 'Emoji presentation' });
