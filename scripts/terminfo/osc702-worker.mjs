import { runReportWorker } from './sixel-reports-worker.mjs';
import { planFor, prefix } from './osc702-contracts.mjs';

await runReportWorker(planFor, prefix);
