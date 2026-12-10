// Verbatim spans of the digest-pinned terminfo.dev 4.0.0 extensions.truecolor callback
// and the two helpers it calls. extensions-truecolor-publication.mjs rebuilds this file's
// exact text from the pinned bundle and the measured collector before every call, so any
// edit here makes the replay refuse to run. Do not reformat.
function parserStateResult(pass, expected, state, note) {
  const response = JSON.stringify(state);
  return {
    pass: pass === true,
    response,
    ...note && { note },
    observation: {
      outcome: pass === null ? "inconclusive" : pass ? "supported" : "unsupported",
      ...pass === null && { reason: "insufficient-evidence" },
      evidence: "parser-state",
      ...note && { note }
    },
    ...pass !== null && {
      assertions: [{ kind: pass ? "positive" : "negative", expected, observed: response }]
    }
  };
}
function sameRgbCells(left, right) {
  return left.r === right.r && left.g === right.g && left.b === right.b;
}
export const pinnedExtensionTruecolorCallback = (ctx) => {
        const first = { r: 255, g: 128, b: 0 };
        const second = { r: 17, g: 97, b: 201 };
        ctx.feed("C\x1B[31mA\x1B[34mB\x1B[38;2;255;128;0mX\x1B[38;2;17;97;201mY");
        const baseline = ctx.getCell(0, 0);
        const controlFirst = ctx.getCell(0, 1);
        const controlSecond = ctx.getCell(0, 2);
        const targetFirst = ctx.getCell(0, 3);
        const targetSecond = ctx.getCell(0, 4);
        const state = { baseline, controlFirst, controlSecond, targetFirst, targetSecond };
        const expected = "Two distinct direct-RGB foreground samples match their requested values";
        const same = (a, b) => a !== null && a !== undefined && a.r === b.r && a.g === b.g && a.b === b.b;
        if (baseline.char !== "C" || controlFirst.char !== "A" || controlSecond.char !== "B" || targetFirst.char !== "X" || targetSecond.char !== "Y" || !targetFirst.fg || !targetSecond.fg) {
          return parserStateResult(null, expected, state, "RGB targets or controls were not exposed");
        }
        if (!controlSecond.fg || same(controlSecond.fg, first)) {
          return parserStateResult(null, expected, state, "The preceding color can mimic an ignored RGB request");
        }
        if (same(targetFirst.fg, first) && same(targetSecond.fg, second)) {
          return parserStateResult(true, expected, state);
        }
        if (controlFirst.fg && !sameRgbCells(controlFirst.fg, controlSecond.fg)) {
          return parserStateResult(false, expected, state);
        }
        return parserStateResult(null, expected, state, "Independent color-channel calibration was absent");
};
