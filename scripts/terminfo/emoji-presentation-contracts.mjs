import { charsetsFlagBits, charsetsRow } from './charsets-contracts.mjs';
import { cases } from './unicode-width-contracts.mjs';
import { requireRendering } from './unicode-rendering-contracts.mjs';

const flag = cases.find(item => item.id === 'text.wide.emoji-flags');
const vs16 = cases.find(item => item.id === 'text.wide.emoji-vs16');
const party = cases.find(item => item.id === 'text.wide.emoji');
export const specimens = Object.freeze({
    us: { text: flag.sample, id: flag.id, width: flag.width },
    canada: { text: '\u{1f1e8}\u{1f1e6}', width: 2 },
    indicatorU: { text: '\u{1f1fa}', width: 2 },
    indicatorS: { text: '\u{1f1f8}', width: 2 },
    bare: { text: '\u263a', width: 1 },
    vs15: { text: '\u263a\ufe0e', width: 1 },
    vs16: { text: vs16.sample, id: vs16.id, width: vs16.width },
    party: { text: party.sample, width: party.width },
});

export const row = 2;
export const column = 3;
const scope = Object.freeze({ id: 'ntilde-owned-emoji-presentation-v1', persistence: 'Off', deadlineMs: 90000 });
const prefix = 'uepres-';
const nonce = runId => 'EMOJI_PRESENTATION_' + runId;
const cup = col => '\x1b[' + (row + 1) + ';' + (col + 1) + 'H';
const guards = '\x1b[?25l\x1b[2J' + cup(column - 1) + 'L' + cup(column + 2) + 'R' + cup(column);

function specimenStep([key, specimen], repeat) {
    return { stage: key + (repeat ? '-repeat' : ''), bytes: guards + specimen.text, scene: specimen,
        cursor: [row, column + specimen.width], query: true, capture: true };
}

function planFor(runId, cursorVisible) {
    const entries = Object.entries(specimens);
    return [
        { stage: 'start', bytes: null, capture: true },
        { stage: 'bind', bytes: '\x1b[?1049h\x1b[2J\x1b[H' + nonce(runId) },
        { stage: 'blank', bytes: guards, scene: {}, cursor: [row, column], query: true, capture: true },
        ...entries.map(entry => specimenStep(entry, false)),
        ...entries.toReversed().map(entry => specimenStep(entry, true)),
        { stage: 'finish', bytes: '\x1b[?1049l\x1b[?25' + (cursorVisible ? 'h' : 'l'), capture: true },
    ];
}

function verifyScene(screen, step) {
    const { text = '', width = 0 } = step.scene;
    const { wide, continuation, extended, defaultColors } = charsetsFlagBits;
    const line = ' '.repeat(column - 1) + 'L' + text + ' '.repeat(2 - width) + 'R';
    const anchor = (width === 2 ? wide : 0) | (text.length > 1 ? extended : 0);
    requireRendering(screen.lines.every((value, index) => value === (index === row ? line : '')), 'specimen or guard text differs');
    for (let index = 0; index < screen.rows; index++) {
        const flags = index === row ? { [column]: anchor, [column + 1]: width === 2 ? continuation : 0 } : {};
        requireRendering(charsetsRow(screen, index).every((cell, col) => cell.neutral
            && cell.flags === (defaultColors | (flags[col] ?? 0))), 'specimen or guard cell flags differ');
    }
}

export { da } from './unicode-rendering-contracts.mjs';
export { planFor, prefix, scope };
export const contract = { scope, prefix, nonce, planFor, verifyScene };
