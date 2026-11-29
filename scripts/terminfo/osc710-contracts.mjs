import { isDeepStrictEqual as same } from 'node:util';
import { fontSizeIntegerPoints } from './font-size-contracts.mjs';
import { leave, rawText } from './sixel-reports-contracts.mjs';

export const caseId = 'extensions.osc710-font-normal';
export const effectId = 'ntilde-osc710-normal-font-effect-v1';
export const scope = Object.freeze({ id: 'ntilde-owned-osc710-font-normal-v1', persistence: 'Off', deadlineMs: 90000 });
export const prefix = 'osc710-';
export const baselineFamily = 'JetBrains Mono NL';
export const targetFamily = 'Menlo';
export const fontSize = 16;
export const marker = runId => 'NTILDE_710_' + runId;
const hex = value => Buffer.from(value, 'ascii').toString('hex');
const esc = '\x1b';
const bel = '\x07';
const st = esc + '\\';
const control = esc + ']7770;?' + bel;
const osc710 = (value, terminator) => esc + ']710;' + value + terminator;

export function requireFont(condition, detail) {
    if (!condition) throw new Error('OSC 710 evidence: ' + detail);
}

export function planFor(runId) {
    const exchange = (stage, kind, request) => ({ stage, kind, request });
    return [
        { stage: 'start' },
        { stage: 'bind', write: esc + '[?1049h' + esc + '[2J' + esc + '[H' + esc + '[31;4m'
            + marker(runId) + esc + '[0m' + esc + '[3;4H' },
        exchange('control-before', 'delivery', control),
        exchange('query-bel', 'query', osc710('?', bel)),
        exchange('query-st', 'query', osc710('?', st)),
        exchange('setter-bel', 'setter', osc710('xft:' + targetFamily, bel)),
        exchange('setter-st', 'setter', osc710('xft:' + targetFamily, st)),
        exchange('control-after', 'delivery', control),
        { stage: 'finish', write: leave },
        { stage: 'change', family: targetFamily },
        { stage: 'restore', family: baselineFamily },
        { stage: 'seal' },
    ];
}

export function exchangeResult(step, frame, used) {
    requireFont(frame.requestBytes === step.request, 'exchange request or order changed');
    const reply = rawText(frame.sample, used);
    const terminator = step.request.endsWith(bel) ? bel : st;
    const empty = osc710('', terminator);
    const replyPrefix = esc + ']710;';
    const payload = reply.startsWith(replyPrefix) && reply.endsWith(terminator)
        ? reply.slice(replyPrefix.length, -terminator.length) : null;
    let observed = 'unexpected-bytes';
    if (reply === '') observed = 'completed-silence';
    else if (reply === empty) observed = 'empty-framed-reply';
    else if (payload && !payload.includes(esc) && !payload.includes(bel)) observed = 'font-description-reply';
    const { fontGeometry, cellGeometry } = frame.metadata;
    if (step.kind === 'delivery') {
        const points = fontSizeIntegerPoints({ ...cellGeometry, ...fontGeometry });
        observed = reply === esc + ']7770;' + points + bel ? 'passed' : 'failed';
    }
    return { stage: step.stage, kind: step.kind, requestHex: hex(step.request), replyHex: hex(reply),
        fenceHex: hex(frame.sample.barrier), completed: true, observed };
}

export function grades(exchanges, { fontChanged, restored, statePreserved }) {
    const delivery = exchanges.filter(row => row.kind === 'delivery');
    const deliveryPassed = delivery.length === 2 && delivery.every(row => row.observed === 'passed');
    const validSilence = row => row.completed && row.observed === 'completed-silence';
    const query = exchanges.filter(row => row.kind === 'query');
    const setter = exchanges.filter(row => row.kind === 'setter');
    const queryOutcome = deliveryPassed && query.length === 2 && query.every(validSilence) ? 'unsupported' : 'inconclusive';
    const setterOutcome = deliveryPassed && fontChanged && restored && setter.length === 2 && setter.every(row => validSilence(row)
        && row.fontUnchanged && row.stateUnchanged) ? 'unsupported' : 'inconclusive';
    return {
        query: queryOutcome, setter: setterOutcome,
        outcome: statePreserved && queryOutcome === 'unsupported' && setterOutcome === 'unsupported' ? 'unsupported' : 'inconclusive',
        deliveryPassed, fontChanged, restored,
    };
}

export function sameFont(a, b) {
    return same(a.pixel.renderDetails.font, b.pixel.renderDetails.font);
}
