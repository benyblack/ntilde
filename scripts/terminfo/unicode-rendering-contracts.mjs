import { cases } from './unicode-width-contracts.mjs';

export const scope = Object.freeze({ id: 'ntilde-owned-unicode-rendering-v1', persistence: 'Off', deadlineMs: 90000 });
export const prefix = 'urender-';
export const nonce = runId => 'UNICODE_RENDER_' + runId;
export const da = '\x1b[c';
export const family = 'Menlo';
export const sizeDip = 26;
export const column = 3;
export const combiningRow = 2;
export const emojiRow = 4;
export const combining = cases.find(item => item.id === 'text.combining');
export const emoji = cases.find(item => item.id === 'text.wide.emoji-zwj');
export const components = emoji.sample.split('\u200d');
export const componentColumns = [column, column + 3, column + 6];

const cup = (row, col) => '\x1b[' + (row + 1) + ';' + (col + 1) + 'H';
const hideAndClear = '\x1b[?25l\x1b[2J';
const render = (stage, bytes, scene, cursor) => ({ stage, bytes, scene, cursor, query: true, capture: true });
const control = cup(combiningRow, column) + 'e' + components.map((text, i) => cup(emojiRow, componentColumns[i]) + text).join('');
const target = cup(combiningRow, column) + combining.sample + cup(emojiRow, column) + emoji.sample;

export function planFor(runId, cursorVisible) {
    return [
        { stage: 'start', bytes: null, capture: true },
        { stage: 'bind', bytes: '\x1b[?1049h\x1b[2J\x1b[H' + nonce(runId) },
        render('blank', hideAndClear + cup(0, 0), 'blank', [0, 0]),
        render('control-base', hideAndClear + cup(combiningRow, column) + 'e', 'base', [combiningRow, column + 1]),
        render('controls', control, 'control', [emojiRow, componentColumns.at(-1) + 2]),
        render('target-accent', hideAndClear + cup(combiningRow, column) + combining.sample, 'accent', [combiningRow, column + combining.width]),
        render('targets', target, 'target', [emojiRow, column + emoji.width]),
        render('controls-repeat', hideAndClear + control, 'control', [emojiRow, componentColumns.at(-1) + 2]),
        render('targets-repeat', hideAndClear + target, 'target', [emojiRow, column + emoji.width]),
        { stage: 'finish', bytes: '\x1b[?1049l\x1b[?25' + (cursorVisible ? 'h' : 'l'), capture: true },
    ];
}

export function requireRendering(condition, description) {
    if (!condition) throw new Error('Unicode rendering: ' + description);
}
