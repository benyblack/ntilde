import { bytes, deccolm, homeClear } from './protocol.mjs';

const clamp = bytes('\x1b[2;500H');
const prepare = bytes('\x1b[?6l\x1b[?69l\x1b[r') + homeClear;

export const clampSubject = 'ghostty-deccolm-clamp';

// Pane width comes from native layout. The last column comes from CPR after CUP.
// Mode states are DECRPM Pm values (1 = set, 2 = reset).
export const clampPlan = [
    { name: 'prepared', payload: prepare, pane: 80, cursor: [1, 1], modes: [2, 2] },
    { name: 'in-range', payload: bytes('\x1b[2;73H'), pane: 80, cursor: [2, 73], modes: [2, 2] },
    { name: 'baseline-clamp', payload: clamp, pane: 80, cursor: [2, 80], modes: [2, 2] },
    { name: 'disabled-set', payload: deccolm.set + clamp, pane: 80, cursor: [2, 80], modes: [2, 2] },
    { name: 'enable', payload: deccolm.allow + clamp, pane: 80, cursor: [2, 80], modes: [2, 1] },
    { name: 'set', payload: deccolm.set + clamp, pane: 80, cursor: [2, 132], modes: [1, 1] },
    { name: 'reset', payload: deccolm.reset + clamp, pane: 80, cursor: [2, 80], modes: [2, 1] },
    { name: 'disallow', payload: deccolm.disallow + clamp, pane: 80, cursor: [2, 80], modes: [2, 2] },
    { name: 'native-wide', resize: 132, payload: clamp, pane: 132, cursor: [2, 132], modes: [2, 2] },
    { name: 'wide-enable', payload: deccolm.allow + clamp, pane: 132, cursor: [2, 132], modes: [2, 1] },
    { name: 'wide-reset', payload: deccolm.reset + clamp, pane: 132, cursor: [2, 80], modes: [2, 1] },
    { name: 'wide-disallow', payload: deccolm.disallow + clamp, pane: 132, cursor: [2, 132], modes: [2, 2] },
    { name: 'native-restored', resize: 80, payload: clamp, pane: 80, cursor: [2, 80], modes: [2, 2] },
    { name: 'final', payload: homeClear, pane: 80, cursor: [1, 1], modes: [2, 2] },
];

// The comparison still sends the same bytes in the same order. Fence and allow
// window operations to settle before CUP on peers with asynchronous resizing.
export const peerClampSubjects = Object.freeze({
    'ntilde-deccolm-clamp': 'ntilde',
    'iterm2-deccolm-clamp': 'iterm2',
    'iterm2-resize-allowed-deccolm-clamp': 'iterm2-resize-allowed',
});

const modeRequests = {
    'disabled-set': deccolm.set,
    enable: deccolm.allow,
    set: deccolm.set,
    reset: deccolm.reset,
    disallow: deccolm.disallow,
    'wide-enable': deccolm.allow,
    'wide-reset': deccolm.reset,
    'wide-disallow': deccolm.disallow,
};

export const peerClampPlan = clampPlan.map(({ name, payload, resize }) => {
    const modeRequest = modeRequests[name] ?? '';
    const requestsWidth = ['set', 'reset', 'wide-reset'].includes(name);
    return { name, modeRequest, payload: payload.slice(modeRequest.length), resize, requestsWidth };
});
