import { validateInputBytes } from './input-state.mjs';
import { da, leave, rawText } from './sixel-reports-contracts.mjs';
import { da1 } from './device-identity-contracts.mjs';

export const caseId = 'extensions.osc701-locale';
export const scope = Object.freeze({ id: 'ntilde-owned-osc701-locale-v1', persistence: 'Off', deadlineMs: 90000 });
export const prefix = 'osc701-';
export const query = '\x1b]701;?\x07';
export const utf8 = 'en_US.UTF-8', alternate = 'en_US.ISO8859-1';
export const setLocale = locale => '\x1b]701;' + locale + '\x07';
export const marker = runId => 'NTILDE_701_' + runId;
export const specimen = '\u00e9';
const latin = '\u00c3\u00a9';
const versionQuery = '\x1b[>q';
const specimenWrite = (row, label, value) => '\x1b[' + row + ';1H' + label + '[' + value + ']';
const reset = '\x1bc';
export const restore = leave + setLocale(utf8) + reset;
export const hex = value => Buffer.from(value, 'utf8').toString('hex');

export function requireLocale(condition, detail) {
    if (!condition) throw new Error('OSC 701 evidence: ' + detail);
}

export function planFor(runId) {
    const exchange = (stage, request) => ({ stage, exchange: true, write: request });
    return [
        { stage: 'start' },
        { stage: 'latin1-control-mode', write: '\x1b%@' },
        { stage: 'alternate-control', write: specimenWrite(2, 'L', specimen) },
        { stage: 'control-reset', write: reset },
        { stage: 'bind', write: '\x1b[?1049h\x1b[2J\x1b[H' + marker(runId) },
        exchange('delivery-before', versionQuery),
        exchange('pinned-terminal', query + da),
        exchange('explicit', query),
        { stage: 'before-setter', write: specimenWrite(3, 'B', specimen) },
        exchange('setter', setLocale(alternate)),
        { stage: 'after-setter', write: specimenWrite(4, 'A', specimen) },
        exchange('restore-request', setLocale(utf8)),
        { stage: 'after-restore', write: specimenWrite(5, 'R', specimen) },
        exchange('delivery-after', versionQuery),
        { stage: 'finish', write: leave },
        { stage: 'seal' },
    ];
}

export function classifyReply(reply, completed) {
    if (!completed) return 'timeout';
    if (reply.length === 0) return 'completed-silence';
    const frame = /^\x1b\]701;([A-Za-z0-9_.@-]*)(?:\x07|\x1b\\)$/.exec(reply.toString('latin1')); // NOSONAR: ESC and BEL frame OSC.
    if (!frame || frame[0].length !== reply.length) return 'unexpected-reply';
    return frame[1] ? 'locale-reply' : 'framed-empty-reply';
}

export function verifyExchange(step, frame, used, version) {
    requireLocale(frame.requestBytes === step.write, 'exchange request differs');
    validateInputBytes(frame.sample, null, used, false);
    const raw = Buffer.from(frame.sample.hex, 'hex');
    let reply = raw;
    if (step.stage === 'pinned-terminal') {
        const sentinel = Buffer.from(da1, 'ascii');
        requireLocale(raw.subarray(-sentinel.length).equals(sentinel), 'pinned DA1 sentinel was missing');
        reply = raw.subarray(0, -sentinel.length);
    }
    const control = step.write === versionQuery;
    if (control) requireLocale(reply.equals(Buffer.from('\x1bP>|Ntilde ' + version + '\x1b\\')), 'XTVERSION delivery failed');
    const kind = control ? 'delivery-control' : classifyReply(reply, true);
    requireLocale(kind !== 'unexpected-reply', 'partial, foreign, or duplicate reply');
    return { stage: step.stage, wireRequestHex: hex(step.write), rawHex: raw.toString('hex'), replyHex: reply.toString('hex'),
        fenceHex: hex(frame.sample.barrier), nonces: frame.sample.nonces, completed: true, kind };
}

export function verifyWrite(step, frame, used) {
    requireLocale(frame.requestBytes === step.write && rawText(frame.sample, used) === '', 'fixture write or response differs');
}

export function verifyControlRows(lines, cursor, row, label, decoded) {
    const match = /^([LBAR])\[([^\]\x00-\x1f]{0,8})\]$/.exec(lines[row]); // NOSONAR: specimen cells must exclude C0 controls.
    requireLocale(match?.[1] === label && cursor.row === row && cursor.col === Array.from(lines[row]).length,
        'specimen boundaries or cursor differ');
    if (decoded !== undefined) requireLocale(match[2] === decoded, 'alternate cell control differs');
    return match[2];
}

export function verifyLocaleControls(records) {
    requireLocale(Array.isArray(records) && records.length === 2, 'locale controls are missing');
    const expected = [[utf8, 'UTF-8', specimen], [alternate, 'ISO8859-1', latin]];
    for (const [index, [locale, charmap, decoded]] of expected.entries()) {
        const record = records[index];
        requireLocale(record?.locale === locale && record.charmapHex === hex(charmap + '\n')
            && record.inputHex === hex(specimen) && record.outputHex === hex(decoded), 'system locale or independent decode control differs');
    }
}

export function gradeSetter({ before, after, restored, alternateCells }, exchange) {
    requireLocale(restored === before, 'decoder specimen did not restore');
    if (exchange.kind !== 'completed-silence' || before !== specimen || alternateCells !== latin
        || (after !== before && after !== alternateCells)) {
        return { outcome: 'inconclusive', reason: 'observations do not establish the expected decoder transition' };
    }
    return after === alternateCells
        ? { outcome: 'supported', reason: 'specimen changed to the verified alternate decoding' }
        : { outcome: 'unsupported', reason: 'specimen retained its original decoding after the fenced setter' };
}
