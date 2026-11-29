import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { QualificationDataError, repoRoot } from './qualification-data.mjs';

const cases = new Map([
  ['text.combining', { label: 'Combining accent' }],
  ['text.wide.emoji', { label: 'Wide emoji' }],
  ['text.wide.emoji-flags', { label: 'Regional-indicator flag' }],
  ['text.wide.emoji-vs16', { label: 'Emoji presentation (VS16)' }],
  ['text.wide.emoji-zwj', { label: 'Emoji ZWJ sequence' }],
  ['unicode.east-asian-ambiguous', { label: 'East Asian ambiguous width', sample: '●' }],
  ['unicode.grapheme-cursor', { label: 'Grapheme cursor movement', sample: '👨‍👩‍👧' }],
  ['unicode.wrap-boundary', { label: 'Wide character at line wrap', sample: '中' }],
]);
const verdicts = new Set(['supported', 'unsupported', 'inconclusive']);
const check = (ok, message) => {
  if (!ok) throw new QualificationDataError('Unicode summary: ' + message);
};

function readPublication(base, publication) {
  check(/^docs\/qa\/terminfo\/[a-z0-9-]+$/.test(publication.path), 'invalid publication path');
  const readPinned = (name) => {
    const text = readFileSync(path.join(base, publication.path, name), 'utf8').replaceAll('\r\n', '\n');
    check(createHash('sha256').update(text).digest('hex') === publication.sha256[name], publication.path + '/' + name + ' differs from the pinned publication');
    return text;
  };
  const report = JSON.parse(readPinned('report.json'));
  readPinned('report.md');
  check(report.schemaVersion === 1, 'unknown report format for ' + publication.path);
  return report;
}

function readCellRows(report, reportUrl, rows) {
  check(report.baseline === 'unicode' && Array.isArray(report.rows), 'invalid Unicode cell report');
  for (const row of report.rows) {
    const fixture = cases.get(row.id);
    check(fixture && !rows.has(row.id), 'unexpected or duplicate case ' + row.id);
    check(verdicts.has(row.terminal) && verdicts.has(row.effect), 'invalid cell verdict for ' + row.id);
    rows.set(row.id, {
      id: row.id,
      label: fixture.label,
      sample: row.sample ?? fixture.sample,
      pinnedPty: row.terminal,
      storedCells: row.effect,
      cellReportUrl: reportUrl,
    });
  }
}

function readPixelRows(report, reportUrl, pixels) {
  const initial = report.runs?.baseline?.outcomes;
  const followUp = report.runs?.fixed?.outcomes;
  check(initial && followUp && Object.keys(initial).length === Object.keys(followUp).length, 'pixel runs have different case counts');
  for (const [id, result] of Object.entries(followUp)) {
    check(cases.has(id) && !pixels.has(id), 'unexpected or duplicate pixel case ' + id);
    check(verdicts.has(initial[id]?.outcome) && verdicts.has(result.outcome), 'invalid paired pixel verdicts for ' + id);
    pixels.set(id, { initial: initial[id].outcome, followUp: result.outcome, reportUrl });
  }
}

export function buildUnicodeSummary({ base = repoRoot } = {}) {
  const pin = JSON.parse(readFileSync(path.join(base, 'site/unicode-source.json'), 'utf8'));
  check(pin.schemaVersion === 1 && Array.isArray(pin.publications), 'unknown source pin');
  check(/^[a-f0-9]{40}$/.test(pin.evidenceRef), 'evidence link must name a commit');
  const rows = new Map();
  const pixels = new Map();
  for (const publication of pin.publications) {
    const report = readPublication(base, publication);
    const reportUrl = 'https://github.com/benyblack/ntilde/blob/' + pin.evidenceRef + '/' + publication.path + '/report.md';
    if (publication.kind === 'cells') readCellRows(report, reportUrl, rows);
    else if (publication.kind === 'pixels') readPixelRows(report, reportUrl, pixels);
    else check(false, 'unknown publication kind');
  }
  check(rows.size === cases.size, 'missing Unicode baseline cases');
  const results = [...rows.values()].map(row => ({ ...row, pixels: pixels.get(row.id) ?? null }));
  return {
    rows: results,
    totals: {
      cases: results.length,
      pinnedSupported: results.filter(row => row.pinnedPty === 'supported').length,
      storedSupported: results.filter(row => row.storedCells === 'supported').length,
      pixelCases: pixels.size,
      pixelSupported: results.filter(row => row.pixels?.followUp === 'supported').length,
    },
    reproduction: 'node scripts/terminfo/unicode-width-rendering-publication.mjs --check',
  };
}
