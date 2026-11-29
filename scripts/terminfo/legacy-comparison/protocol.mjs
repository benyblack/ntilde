const esc = '\x1b';
export const bytes = (text) => Buffer.from(text, 'ascii').toString('hex');
export const query = bytes(esc + '[6n' + esc + '[18t' + esc + '[16t' + esc + '[?3$p' + esc + '[?40$p' + esc + '[c');
export const homeClear = bytes(esc + '[2J' + esc + '[H');
export const deccolm = Object.freeze({
    allow: bytes(esc + '[?40h'),
    set: bytes(esc + '[?3h'),
    reset: bytes(esc + '[?3l'),
    disallow: bytes(esc + '[?40l'),
});
export const osc720 = Object.freeze({
    bare: bytes(esc + ']720\x07'),
    count: bytes(esc + ']720;7' + esc + '\\'),
});
const palette = {
    red: '255;0;0', yellow: '255;255;0', blue: '0;0;255',
    cyan: '0;255;255', green: '0;255;0', magenta: '255;0;255',
};
const swatch = (color, width) => esc + '[48;2;' + palette[color] + 'm' + ' '.repeat(width) + esc + '[m';
const seed = (top, bottom) => bytes(esc + '[2J' + esc + '[2;1H' + swatch('red', 3) + top +
    esc + '[5;1H' + swatch('red', 3) + bottom + esc + '[4;7H');
export const decSeed = seed(' SEED ALPHA', ' SEED BRAVO');
export const resetSeed = seed(' SEED CHARLIE', ' SEED DELTA');
export const output = bytes(swatch('yellow', 3) + ' PRINT WITNESS');
export const rightEdge = (cols) => bytes(esc + `[1;${cols - 2}H` + swatch('blue', 3));
function numberLine(number) {
    const bitColors = number.toString(2).padStart(8, '0').split('').map(bit => bit === '0' ? 'green' : 'magenta');
    const code = ['cyan', ...bitColors, 'cyan'].map(color => swatch(color, 2)).join('');
    return code + ` LINE ${String(number).padStart(4, '0')} MARK`;
}
export const scrollSeed = bytes(esc + '[3J' + esc + '[2J' + esc + '[H' +
    Array.from({ length: 160 }, (_, i) => numberLine(i + 1)).join('\r\n'));

export function parseReply(hex) {
    const text = Buffer.from(hex, 'hex').toString('ascii');
    const pair = (pattern) => text.match(pattern)?.slice(1).map(Number) ?? null;
    return {
        delivered: /\x1b\[\?[0-9;]+c$/.test(text),
        cursor: pair(/\x1b\[(\d+);(\d+)R/),
        grid: pair(/\x1b\[8;(\d+);(\d+)t/),
        mode3: pair(/\x1b\[\?3;(\d+)\$y/)?.[0] ?? null,
        mode40: pair(/\x1b\[\?40;(\d+)\$y/)?.[0] ?? null,
        cell: pair(/\x1b\[6;(\d+);(\d+)t/),
    };
}
