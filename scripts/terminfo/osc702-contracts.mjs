import { da, leave, rawText } from './sixel-reports-contracts.mjs';
import { da1 } from './device-identity-contracts.mjs';

export const caseId = 'extensions.osc702-version';
export const scope = Object.freeze({ id: 'ntilde-owned-osc702-version-v1', persistence: 'Off', deadlineMs: 90000 });
export const prefix = 'osc702-';
export const bare = '\x1b]702\x07';
export const explicit = '\x1b]702;?\x07';
export const explicitSt = '\x1b]702;?\x1b\\';
export const versionQuery = '\x1b[>q';
export const title = runId => 'OSC 702 ' + runId;
export const marker = runId => 'NTILDE_702_' + runId;
const malformed = '\x1b]702;?;extra\x07';
const setTitle = value => '\x1b]2;' + value + '\x07';
const hex = value => Buffer.from(value, 'ascii').toString('hex');

export function requireOsc702(condition, reason) {
    if (!condition) throw new Error('OSC 702 evidence: ' + reason);
}

export function planFor(runId) {
    const query = (stage, request, pinned = false) => ({ stage, request, pinned,
        sample: true, queries: [pinned ? request + da : request] });
    return [
        { stage: 'start' },
        { stage: 'bind', write: '\x1b[?1049h\x1b[2J\x1b[H\x1b[31;4m' + marker(runId)
            + '\x1b[0m\x1b[3;4H' + setTitle(title(runId)) },
        query('xtversion', versionQuery),
        query('bare', bare),
        query('pinned-terminal', bare, true),
        query('explicit-bel', explicit),
        query('malformed', malformed),
        query('explicit-st', explicitSt),
        query('recovery', versionQuery),
        { stage: 'finish', write: leave + setTitle('') },
        { stage: 'seal' },
    ];
}

export function verifyExchange(step, samples, used, version) {
    requireOsc702(samples?.length === 1 && samples[0].requestBytes === step.queries[0], 'query bytes or order changed');
    const raw = rawText(samples[0].sample, used);
    if (step.pinned) requireOsc702(raw.endsWith(da1), 'pinned DA1 sentinel missing or out of order');
    const reply = step.pinned ? raw.slice(0, -da1.length) : raw;
    const control = step.request === versionQuery || step.stage === 'malformed';
    if (step.request === versionQuery) requireOsc702(reply === '\x1bP>|Ntilde ' + version + '\x1b\\', 'XTVERSION delivery control failed');
    if (step.stage === 'malformed') requireOsc702(reply === '', 'malformed parameter produced a reply');
    const terminator = step.request.endsWith('\x07') ? '\x07' : '\x1b\\';
    const expected = '\x1b]702;Ntilde ' + version + terminator;
    let verdict = reply === '' ? 'unsupported' : 'inconclusive';
    if (reply === expected) verdict = 'supported';
    const oscFrames = [...reply.matchAll(/\x1b\]702;[^\x07\x1b]+(?:\x07|\x1b\\)/g)].map(match => match[0]); // NOSONAR: ESC and BEL are the protocol's framing bytes.
    const replyFramesHex = control ? [hex(reply)].filter(Boolean) : oscFrames.map(hex);
    return { stage: step.stage, request: step.request, requestHex: hex(step.request), wireRequestHex: hex(samples[0].requestBytes),
        raw, rawHex: hex(raw), reply, replyHex: hex(reply), replyCount: replyFramesHex.length,
        replyFramesHex,
        sentinelHex: step.pinned ? hex(da1) : null, fenceHex: hex(samples[0].sample.barrier), completed: true,
        ...(control ? { control: 'passed' } : { verdict }) };
}
