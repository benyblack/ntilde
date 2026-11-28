import { charsetsFlagBits, charsetsRow } from './charsets-contracts.mjs';
import { ambiguous, boundaryPlan, cjk, requireBoundary } from './unicode-boundary-contracts.mjs';
import { home } from './unicode-width-contracts.mjs';

export { da } from './unicode-rendering-contracts.mjs';
export const scope = Object.freeze({ id: 'ntilde-owned-unicode-width-rendering-v1', persistence: 'Off', deadlineMs: 90000 });
export const prefix = 'uwrender-';
export const nonce = runId => 'UNICODE_WIDTH_RENDER_' + runId;

export const wrapId = 'unicode.wrap-boundary';
export const ambiguousId = 'unicode.east-asian-ambiguous';
export const interior = Object.freeze({ row: 3, col: 4, width: 2 });
export const circle = Object.freeze({ row: 5, col: 4, width: 1 });

const clear = home + '\x1b[2J';
const cup = (row, col) => '\x1b[' + (row + 1) + ';' + (col + 1) + 'H';
const step = (stage, bytes, cursor, lines, anchor, options) => ({
    stage, bytes, cursor, scene: { lines, anchor, pendingWrap: options?.pendingWrap ?? false },
    query: true, capture: options?.capture ?? true,
});
const { wide, continuation, defaultColors } = charsetsFlagBits;

function wrapSteps(cols) {
    const exact = new Map(boundaryPlan(cols).map(entry => [entry.stage, entry.bytes]));
    const full = 'A'.repeat(cols), short = 'A'.repeat(cols - 1), edge = [0, cols - 1];
    const anchor = { row: 1, col: 0, width: 2 };
    return [
        step('parser-wrap-clear', exact.get('parser-wrap-clear'), [0, 0], [], null, { capture: false }),
        step('parser-wrap-seed', exact.get('parser-wrap-seed'), edge, [full], null, { capture: false, pendingWrap: true }),
        step('parser-wrap-origin', exact.get('parser-wrap-origin'), edge, [full]),
        step('parser-wrap-target', exact.get('parser-wrap-target'), [1, 2], [full, cjk], anchor),
        step('terminal-wrap-clear', exact.get('terminal-wrap-clear'), [0, 0], [], null, { capture: false }),
        step('terminal-wrap-seed', exact.get('terminal-wrap-seed'), edge, [short]),
        step('terminal-wrap-target', exact.get('terminal-wrap-target'), [1, 2], [short, cjk], anchor),
    ];
}

function controlSteps() {
    const { row, col } = interior, at = cup(row, col);
    const { row: circleRow, col: circleCol } = circle;
    const circleAt = cup(circleRow, circleCol), left = ' '.repeat(circleCol - 1) + 'L';
    const guards = clear + cup(circleRow, circleCol - 1) + 'L' + cup(circleRow, circleCol + 1) + 'X' + circleAt;
    return [
        step('blank', '\x1b[?25l' + clear, [0, 0], []),
        step('interior-before', at, [row, col], []),
        step('interior-target', cjk, [row, col + interior.width], { [row]: ' '.repeat(col) + cjk }, interior),
        step('ambiguous-before', guards, [circleRow, circleCol], { [circleRow]: left + ' X' }),
        step('ambiguous-target', ambiguous, [circleRow, circleCol + circle.width],
            { [circleRow]: left + ambiguous + 'X' }, circle),
    ];
}

export function planFor(runId, cursorVisible, cols) {
    return [
        { stage: 'start', bytes: null, capture: true },
        { stage: 'bind', bytes: '\x1b[?1049h' + clear + nonce(runId) },
        ...controlSteps(),
        ...wrapSteps(cols),
        { stage: 'finish', bytes: '\x1b[?1049l\x1b[?25' + (cursorVisible ? 'h' : 'l'), capture: true },
    ];
}

function verifyScene(screen, { scene: { lines, anchor, pendingWrap } }) {
    requireBoundary(screen.bufferState.pendingWrap === pendingWrap, 'pending-wrap state differs');
    requireBoundary(screen.lines.every((line, row) => line === (lines[row] ?? '')), 'stored row differs');
    for (let row = 0; row < screen.rows; row++) {
        const flags = row === anchor?.row && anchor.width === 2 ? { [anchor.col]: wide, [anchor.col + 1]: continuation } : {};
        requireBoundary(charsetsRow(screen, row).every((cell, col) => cell.neutral
            && cell.flags === (defaultColors | (flags[col] ?? 0))), 'physical cell flags or colors differ');
    }
}

export const contract = { scope, prefix, nonce, planFor, verifyScene };
