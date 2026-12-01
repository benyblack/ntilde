#!/usr/bin/env node
/**
 * Checks the built /qualification/ page. `npm run build` runs it afterwards, so a deploy cannot publish a
 * page that fails it; `npm run check:build` repeats it on an existing dist/: that the page shows exactly
 * the pinned publication's rows, totals and claim, that every link resolves, and that nothing
 * machine-specific reached the HTML. Exits non-zero on the first failed check group.
 *
 * Internal links are resolved against dist/. External links are not fetched (a build must not
 * depend on the network); they are limited to the hosts this page is meant to link to.
 */

import { existsSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { buildModernSummary } from './modern-summary.mjs';
import { buildRichSummary } from './rich-summary.mjs';
import { buildLegacySummary } from './legacy-summary.mjs';
import { buildUnicodeSummary } from './unicode-summary.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const dist = path.resolve(here, '..', 'dist');
const dataFile = path.resolve(here, '..', 'src', 'data', 'ntilde-qualification.json');
const ALLOWED_HOSTS = new Set(['github.com', 'terminfo.dev']);

const failures = [];
const check = (ok, message) => {
  if (!ok) failures.push(message);
};
const decode = (text) =>
  text
    .replaceAll('&#39;', "'")
    .replaceAll('&#x27;', "'")
    .replaceAll('&quot;', '"')
    .replaceAll('&lt;', '<')
    .replaceAll('&gt;', '>')
    .replaceAll('&amp;', '&');

const pageFile = path.join(dist, 'qualification', 'index.html');
if (!existsSync(pageFile) || !existsSync(dataFile)) {
  console.error('[check-qualification-build] build the site first (npm run build): dist/qualification/index.html or the generated data is missing');
  process.exit(1);
}
const html = readFileSync(pageFile, 'utf8');
const data = JSON.parse(readFileSync(dataFile, 'utf8'));
const text = decode(html);

// Rows: exactly the pinned publication's, once each, in order.
const rowIds = [...html.matchAll(/<tr[^>]*\sid="case-([^"]+)"/g)].map((match) => decode(match[1]));
check(rowIds.length === data.totals.total, `page has ${rowIds.length} requirement rows; the publication has ${data.totals.total}`);
check(new Set(rowIds).size === rowIds.length, 'page repeats a requirement id');
check(JSON.stringify(rowIds) === JSON.stringify(data.rows.map((row) => row.id)), 'page rows differ from the publication rows');
const outcomes = { pass: 0, fail: 0, inconclusive: 0 };
for (const match of html.matchAll(/<tr[^>]*\sdata-outcome="([^"]+)"/g)) outcomes[match[1]] += 1;
for (const key of Object.keys(outcomes)) check(outcomes[key] === data.totals[key], `page rows show ${outcomes[key]} ${key}; the publication has ${data.totals[key]}`);

// Claim, totals and source identity.
const headings = [...html.matchAll(/<h1[^>]*>([\s\S]*?)<\/h1>/g)].map((match) => decode(match[1]).trim());
check(headings.length === 1 && headings[0] === 'Core qualification', 'the page is missing the Core qualification heading');
const claim = /<p[^>]*id="q-claim"[^>]*>([^<]*)<\/p>/.exec(text)?.[1]?.trim();
check(claim === data.claim, 'the page does not show the pinned claim');
const tiles = /aria-label="Result totals"[^>]*>([\s\S]*?)<\/dl>/.exec(html)?.[1] ?? '';
const shown = [...tiles.matchAll(/<dd[^>]*>\s*(\d+)\s*<\/dd>/g)].map((match) => Number(match[1]));
const wanted = [data.totals.pass, data.totals.fail, data.totals.inconclusive, data.totals.total];
check(JSON.stringify(shown) === JSON.stringify(wanted), `the page's total tiles show ${JSON.stringify(shown)}; the publication has ${JSON.stringify(wanted)}`);
check(text.includes(data.measurement.runId), 'the page does not name the measured run');
check(text.includes(data.source.publication), 'the page does not name its source publication');
check(text.includes(data.measurement.appRevision) && text.includes(data.measurement.scriptsRevision), 'the page does not show the App and scripts revisions');
check(text.includes('operator-supplied, not independently'), 'the page does not say the version label is unverified');
check(text.includes(data.scope), 'the page does not show the report scope');
const setup = /<pre[^>]*aria-label="Commands to reproduce the check"[^>]*>\s*<code>([\s\S]*?)<\/code>/.exec(text)?.[1];
check(setup?.endsWith(`${data.reproduction.fetchCommand}\n${data.reproduction.command}`), 'the page must fetch the pinned archive before checking it');

// Privacy: nothing machine-specific or secret-shaped.
for (const [pattern, what] of [
  [/\/(?:Users|home|private\/var|tmp)\/[\w.-]/, 'a local path'],
  [/[A-Za-z]:\\[\w.-]/, 'a Windows path'],
  [/localhost|127\.0\.0\.1/, 'a loopback address'],
]) {
  check(!pattern.test(text), `page contains ${what}`);
}

// Links.
// The same rule as astro.config.mjs: unset or the workflow's `__default__` sentinel means the default
// base; an empty value means no prefix.
const configured = process.env.ASTRO_BASE;
const base = (configured === undefined || configured === '__default__' ? '/ntilde' : configured).replace(/\/$/, '');
const ids = new Set([...html.matchAll(/\sid="([^"]+)"/g)].map((match) => decode(match[1])));
const hrefsIn = (markup) => [...markup.matchAll(/<a\s[^>]*?href="([^"]*)"/g)].map((match) => decode(match[1]));
const hrefs = hrefsIn(html);
// Only the page's own links must be pinned to the evidence commit; the shared footer links to main.
const mainHrefs = new Set(hrefsIn(html.slice(html.indexOf('<main'), html.indexOf('</main>'))));
check(mainHrefs.has(`${base}/compatibility/`), 'the page does not link to the compatibility breakdown');
check(hrefs.length > data.totals.total * 2, 'page has suspiciously few links');
const internal = (target) => {
  const clean = target.split('#')[0].split('?')[0];
  const rel = clean.startsWith(`${base}/`) || clean === base ? clean.slice(base.length) : clean;
  const file = path.join(dist, rel);
  return existsSync(file) && (statSync(file).isFile() || existsSync(path.join(file, 'index.html')));
};
for (const href of new Set(hrefs)) {
  if (href.startsWith('#')) {
    check(ids.has(decodeURIComponent(href.slice(1))), `in-page link ${href} has no target`);
  } else if (href.startsWith('https://')) {
    const host = new URL(href).hostname;
    check(ALLOWED_HOSTS.has(host), `external link to unexpected host: ${href}`);
    if (host === 'github.com' && href.includes('/blob/') && mainHrefs.has(href)) {
      check(new RegExp(`/blob/${data.source.evidenceRef}/`).test(href) || href.includes('/beorn/terminfo.dev/'), `evidence link is not pinned to the evidence commit: ${href}`);
    }
  } else if (href.startsWith('/')) {
    check(internal(href), `internal link does not resolve in dist: ${href}`);
  } else if (!href.startsWith('mailto:')) {
    check(false, `unexpected link form: ${href}`);
  }
}

// Compatibility summaries must come from the same publications. The historical
// common-harness table keeps its own rows and counts, independently of these.
const compatibility = readFileSync(path.join(dist, 'compatibility/index.html'), 'utf8');
const modern = buildModernSummary();
const rich = buildRichSummary();
const baselineCard = (baseline) => {
  const card = new RegExp(String.raw`<article[^>]*data-baseline="${baseline}"[^>]*>([\s\S]*?)</article>`).exec(compatibility)?.[1] ?? '';
  check(card.length > 0, `compatibility is missing the ${baseline} summary`);
  return card;
};
const displayedOutcome = (card, outcome) =>
  Number(new RegExp(String.raw`<dd[^>]*data-outcome="${outcome}"[^>]*>\s*(\d+)\s*</dd>`).exec(card)?.[1]);
for (const [baseline, expected, reportUrl] of [
  ['core', data.totals, data.source.links.report],
  ['modern', modern.totals, modern.reportUrl],
]) {
  const card = baselineCard(baseline);
  for (const outcome of ['pass', 'fail', 'inconclusive']) {
    check(displayedOutcome(card, outcome) === expected[outcome], `compatibility ${baseline} ${outcome} differs from the publication`);
  }
  check(card.includes(reportUrl), `compatibility ${baseline} report link is not the pinned source`);
}
const richCard = baselineCard('rich');
const richCoverage = /<p[^>]*data-evidence-coverage[^>]*>([^<]*)<\/p>/.exec(richCard)?.[1];
check(richCoverage === `${rich.measured}/${rich.total} measured`, 'compatibility Rich TUI coverage differs from the publication');
for (const [outcome, count] of Object.entries(rich.outcomes)) {
  check(displayedOutcome(richCard, outcome) === count, `compatibility Rich TUI ${outcome} differs from the publication`);
}
check([rich.reportUrl, rich.jsonUrl].every(url => hrefsIn(richCard).includes(url)), 'compatibility Rich TUI links differ from the pinned sources');
check(compatibility.includes(rich.reproduction), 'compatibility does not show the Rich TUI reproduction command');
const legacy = buildLegacySummary();
const legacyCard = baselineCard('legacy');
const legacyCoverage = /<p[^>]*data-evidence-coverage[^>]*>([^<]*)<\/p>/.exec(legacyCard)?.[1];
check(legacyCoverage === legacy.measured + '/' + legacy.total + ' measured', 'compatibility Legacy coverage differs from the publication');
const legacyTotals = new Map([...legacyCard.matchAll(/<section[^>]*data-legacy-totals="([^"]+)"[^>]*>([\s\S]*?)<\/section>/g)].map(match => [match[1], match[2]]));
for (const group of ['ownedDefault', 'ownedWithChecksumOptIn']) {
  for (const [outcome, count] of Object.entries(legacy[group])) {
    check(displayedOutcome(legacyTotals.get(group) ?? '', outcome) === count, group + ' ' + outcome + ' differs from the Legacy publication');
  }
}
const legacyRows = [...legacyCard.matchAll(/<tr[^>]*data-legacy-case="([^"]+)"[^>]*>([\s\S]*?)<\/tr>/g)];
check(JSON.stringify(legacyRows.map(match => match[1])) === JSON.stringify(legacy.rows.map(row => row.id)), 'compatibility Legacy rows differ from the publication');
for (const [index, row] of legacy.rows.entries()) {
  const markup = legacyRows[index]?.[2] ?? '';
  const verdicts = [...markup.matchAll(/<td[^>]*data-legacy-verdict="([^"]+)"[^>]*>([^<]+)<\/td>/g)];
  check(JSON.stringify(verdicts.map(match => [match[1], match[2].trim().toLowerCase()])) === JSON.stringify(Object.entries(row.outcomes)), 'compatibility Legacy verdicts differ for ' + row.id);
  check(hrefsIn(markup).includes(row.url), 'compatibility Legacy is missing the definition link for ' + row.id);
}
check([legacy.reportUrl, legacy.jsonUrl].every(url => hrefsIn(legacyCard).includes(url)), 'compatibility Legacy links differ from the pinned sources');
check(compatibility.includes(legacy.reproduction), 'compatibility does not show the Legacy reproduction command');
const unicode = buildUnicodeSummary();
const unicodeCard = baselineCard('unicode');
const metrics = Object.fromEntries([...unicodeCard.matchAll(/<dd[^>]*data-unicode-metric="([^"]+)"[^>]*>([^<]+)<\/dd>/g)].map(match => [match[1], match[2]]));
for (const [metric, expected] of Object.entries({
  pinned: unicode.totals.pinnedSupported + '/' + unicode.totals.cases + ' supported',
  stored: unicode.totals.storedSupported + '/' + unicode.totals.cases + ' supported',
  coverage: unicode.totals.pixelCases + '/' + unicode.totals.cases + ' graded',
  rendered: unicode.totals.pixelSupported + '/' + unicode.totals.pixelCases + ' supported',
})) {
  check(metrics[metric] === expected, 'compatibility Unicode metric differs for ' + metric);
}
const unicodeRows = [...unicodeCard.matchAll(/<tr[^>]*data-unicode-case="([^"]+)"[^>]*>([\s\S]*?)<\/tr>/g)];
check(JSON.stringify(unicodeRows.map(match => match[1])) === JSON.stringify(unicode.rows.map(row => row.id)), 'compatibility Unicode rows differ from the publication');
for (const [index, row] of unicode.rows.entries()) {
  const markup = unicodeRows[index]?.[2] ?? '';
  const verdicts = [...markup.matchAll(/<td[^>]*data-unicode-verdict="([^"]+)"[^>]*>([^<]+)<\/td>/g)].map(match => [match[1], match[2].trim().toLowerCase()]);
  const expected = [['pinned', row.pinnedPty], ['stored', row.storedCells]];
  if (row.pixels) expected.push(['initial', row.pixels.initial], ['follow-up', row.pixels.followUp]);
  else expected.push(['pixels', 'no dedicated verdict']);
  check(JSON.stringify(verdicts) === JSON.stringify(expected), 'compatibility Unicode verdicts differ for ' + row.id);
  check(decode(markup).includes(row.sample), 'compatibility Unicode specimen differs for ' + row.id);
  const expectedLinks = row.pixels ? [row.cellReportUrl, row.pixels.reportUrl] : [row.cellReportUrl];
  check(JSON.stringify(hrefsIn(markup)) === JSON.stringify(expectedLinks), 'compatibility Unicode evidence links differ for ' + row.id);
}
check(compatibility.includes(unicode.reproduction), 'compatibility does not show the Unicode reproduction command');
const comparison = JSON.parse(readFileSync(path.resolve(here, '../src/data/common-core-comparison.json'), 'utf8'));
check([...compatibility.matchAll(/<tr[^>]*\sdata-feature-row(?:\s|>)/g)].length === comparison.requirementCount, 'compatibility dropped historical comparison rows');
check(compatibility.includes('Historical comparison:'), 'compatibility does not label the historical comparison');
check(!compatibility.includes('Fresh runs'), 'compatibility presents historical evidence as fresh');

if (failures.length) {
  console.error(`[check-qualification-build] ${failures.length} problem(s):`);
  for (const failure of failures) console.error(`  - ${failure}`);
  process.exit(1);
}
console.log(`[check-qualification-build] ok: ${rowIds.length} rows, ${new Set(hrefs).size} distinct links, claim and identity present`);
