import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { QualificationDataError, repoRoot } from './qualification-data.mjs';

const check = (ok, message) => {
  if (!ok) throw new QualificationDataError(`Rich TUI summary: ${message}`);
};

export function buildRichSummary({ base = repoRoot } = {}) {
  const pin = JSON.parse(readFileSync(path.join(base, 'site/rich-source.json'), 'utf8'));
  check(pin.schemaVersion === 1, 'unknown source pin');
  check(/^docs\/qa\/terminfo\/[a-z0-9-]+$/.test(pin.publication), 'invalid publication path');
  check(/^[a-f0-9]{40}$/.test(pin.evidenceRef), 'evidence link must name a commit');

  const readPinned = (name) => {
    const text = readFileSync(path.join(base, pin.publication, name), 'utf8').replaceAll('\r\n', '\n');
    check(createHash('sha256').update(text).digest('hex') === pin.sha256[name], `${name} differs from the pinned publication`);
    return text;
  };
  const report = JSON.parse(readPinned('published-evidence.json'));
  readPinned('report.md');
  check(report.schemaVersion === 1 && Array.isArray(report.rows), 'invalid evidence report');
  check(report.rows.length === report.totals.cases, 'case count differs from rows');
  check(new Set(report.rows.map(row => row.id)).size === report.rows.length, 'duplicate case ID');

  const outcomes = { supported: 0, unsupported: 0, inconclusive: 0, inapplicable: 0, mixed: 0 };
  const measured = report.rows.filter(row => row.evidence !== null);
  check(measured.length === report.totals.withPublishedNtildeEvidence, 'evidence count differs from rows');
  for (const row of measured) {
    check(Object.hasOwn(outcomes, row.evidence.outcome), `unknown outcome for ${row.id}`);
    outcomes[row.evidence.outcome] += 1;
  }
  for (const [outcome, count] of Object.entries(outcomes)) {
    check(count === (report.totals.publishedOutcomes[outcome] ?? 0), `${outcome} count differs from rows`);
  }

  const url = `https://github.com/benyblack/ntilde/blob/${pin.evidenceRef}/${pin.publication}`;
  return {
    measured: measured.length,
    total: report.rows.length,
    outcomes,
    reportUrl: `${url}/report.md`,
    jsonUrl: `${url}/published-evidence.json`,
    reproduction: 'python3 scripts/terminfo-rich-baseline.py --check',
  };
}
