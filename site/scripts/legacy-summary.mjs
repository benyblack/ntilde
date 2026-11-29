import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { QualificationDataError, repoRoot } from './qualification-data.mjs';

const check = (ok, message) => {
  if (!ok) throw new QualificationDataError('Legacy summary: ' + message);
};

export function buildLegacySummary({ base = repoRoot } = {}) {
  const pin = JSON.parse(readFileSync(path.join(base, 'site/legacy-source.json'), 'utf8'));
  check(pin.schemaVersion === 1 && Number.isSafeInteger(pin.reportVersion), 'unknown source pin');
  check(/^docs\/qa\/terminfo\/[a-z0-9-]+$/.test(pin.publication), 'invalid publication path');
  check(/^[a-f0-9]{40}$/.test(pin.evidenceRef), 'evidence link must name a commit');

  const readPinned = (name) => {
    const text = readFileSync(path.join(base, pin.publication, name), 'utf8').replaceAll('\r\n', '\n');
    check(createHash('sha256').update(text).digest('hex') === pin.sha256[name], name + ' differs from the pinned publication');
    return text;
  };
  const reportStem = 'report-v' + pin.reportVersion;
  const report = JSON.parse(readPinned(reportStem + '.json'));
  readPinned(reportStem + '.md');
  check(report.baseline === 'legacy' && report.schemaVersion === pin.reportVersion && Array.isArray(report.rows), 'invalid Legacy report');
  check(report.rows.length > 0 && report.rows.length === report.totals.denominator, 'case count differs from rows');
  check(new Set(report.rows.map(row => row.id)).size === report.rows.length, 'duplicate case ID');

  const rows = report.rows.map((row) => {
    check(/^\/[a-z-]+\/[a-z0-9-]+$/.test(row.path), 'invalid upstream path for ' + row.id);
    if (row.optIn) {
      check(row.id === 'editing.decrqcra' && row.optIn.setting === 'AllowRectangleChecksumReport' && row.optIn.value === true, 'unexpected opt-in for ' + row.id);
    }
    return {
      id: row.id,
      name: row.name,
      url: 'https://terminfo.dev' + row.path,
      note: row.note,
      outcomes: {
        ownedDefault: row.ownedDefault,
        ownedWithChecksumOptIn: row.optIn?.ownedEffect ?? row.ownedDefault,
        pinnedDefault: row.pinnedVerdict,
        historicalStock: row.historicalStock ?? 'ungraded',
      },
    };
  });
  for (const group of Object.keys(rows[0].outcomes)) {
    const counts = { supported: 0, unsupported: 0, inconclusive: 0 };
    if (group === 'historicalStock') counts.ungraded = 0;
    for (const row of rows) {
      const outcome = row.outcomes[group];
      check(Object.hasOwn(counts, outcome), 'unknown ' + group + ' outcome for ' + row.id);
      counts[outcome] += 1;
    }
    for (const [outcome, count] of Object.entries(counts)) {
      const expected = outcome === 'ungraded' ? report.totals.historicalStockUngraded : report.totals[group][outcome];
      check(count === expected, group + ' ' + outcome + ' count differs from rows');
    }
  }

  const url = 'https://github.com/benyblack/ntilde/blob/' + pin.evidenceRef + '/' + pin.publication + '/' + reportStem;
  return {
    measured: rows.length - report.totals.ownedDefault.inconclusive,
    total: rows.length,
    ownedDefault: report.totals.ownedDefault,
    ownedWithChecksumOptIn: report.totals.ownedWithChecksumOptIn,
    rows,
    reportUrl: url + '.md',
    jsonUrl: url + '.json',
    reproduction: 'node scripts/terminfo-legacy-baseline.mjs --check --v' + pin.reportVersion,
  };
}
