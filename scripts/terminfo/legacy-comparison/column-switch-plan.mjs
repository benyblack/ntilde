import { bytes, deccolm, decSeed, homeClear, output, query, resetSeed } from './protocol.mjs';

export const columnSwitchSubject = 'ntilde-deccolm-switching';
const csi = value => '\x1b[' + value;
const margins = bytes('\x1bP$qr\x1b\\\x1bP$qs\x1b\\' + csi('?69$p'));
export const stageQueries = margins + query;
export const modeQuery = bytes(csi('?3$p'));
export const fence = bytes(csi('c'));

const normalMargins = bytes(csi('?6l') + csi('?69l') + csi('r'));
const seed = artwork => normalMargins + artwork + bytes(csi('2;6r') + csi('?69h') + csi('2;55s') + csi('4;7H'));

// Take the CPR before painting the calibration lines. ED/EL with a blue background
// fills the actual row width, and two red strips 72 cells apart calibrate its pitch.
const red = csi('48;2;255;0;0m') + '   ' + csi('m');
export const clampAndPaint = bytes(csi('2;500H') + csi('6n') +
    csi('8;1H') + red + csi('8;73H') + red +
    csi('10;1H') + csi('48;2;0;0;255m') + csi('2K') + csi('m'));

// Assertions are deliberately specified before collection. The state capture is
// taken before the separate CPR/paint capture can move the cursor or touch pixels.
export const columnStages = [
    { name: 'baseline', payload: normalMargins + homeClear, cols: 80, cursor: [1, 1], modes: [2, 2], geometry: true },
    { name: 'off-set-seed', payload: seed(decSeed), cols: 80, cursor: [4, 7], modes: [2, 2], seeded: true },
    { name: 'off-set', payload: deccolm.set, cols: 80, cursor: [4, 7], modes: [2, 2], seeded: true, geometry: true },
    { name: 'off-reset-seed', payload: seed(resetSeed), cols: 80, cursor: [4, 7], modes: [2, 2], seeded: true },
    { name: 'off-reset', payload: deccolm.reset, cols: 80, cursor: [4, 7], modes: [2, 2], seeded: true, geometry: true },
    { name: 'enable-seed', payload: deccolm.allow + seed(decSeed), cols: 80, cursor: [4, 7], modes: [2, 1], seeded: true },
    { name: 'set', payload: deccolm.set + output, cols: 132, cursor: [1, 18], modes: [1, 1], printed: true, geometry: true },
    { name: 'reset-seed', payload: seed(resetSeed), cols: 132, cursor: [4, 7], modes: [1, 1], seeded: true },
    { name: 'reset', payload: deccolm.reset + output, cols: 80, cursor: [1, 18], modes: [2, 1], printed: true, geometry: true },
    { name: 'disable-seed', payload: deccolm.disallow + seed(decSeed), cols: 80, cursor: [4, 7], modes: [2, 2], seeded: true },
    { name: 'blocked', payload: deccolm.set, cols: 80, cursor: [4, 7], modes: [2, 2], seeded: true, geometry: true },
    { name: 'trusted-wide', resize: 132, payload: normalMargins + homeClear, cols: 132, cursor: [1, 1], modes: [2, 2], geometry: true },
    { name: 'off-wide-reset-seed', payload: seed(resetSeed), cols: 132, cursor: [4, 7], modes: [2, 2], seeded: true },
    { name: 'off-wide-reset', payload: deccolm.reset, cols: 132, cursor: [4, 7], modes: [2, 2], seeded: true, geometry: true },
    { name: 'trusted-restore', resize: 80, payload: normalMargins + homeClear, cols: 80, cursor: [1, 1], modes: [2, 2], geometry: true },
    { name: 'final', payload: normalMargins + homeClear, cols: 80, cursor: [1, 1], modes: [2, 2] },
];
