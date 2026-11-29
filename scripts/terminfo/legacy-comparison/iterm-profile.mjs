import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

/** Write only this run's private profile, including on a fresh iTerm2 install. */
export function writeITermDynamicProfile(directory, runId, profile) {
    mkdirSync(directory, { recursive: true, mode: 0o700 });
    const path = join(directory, `legacy-qa-${runId}.json`);
    writeFileSync(path, JSON.stringify({ Profiles: [profile] }), { flag: 'wx', mode: 0o600 });
    return path;
}
