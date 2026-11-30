// Retained QA evidence archives (docs/qa/**/*.zip) live outside git, as GitHub Release assets
// named by their SHA-256. docs/qa/evidence-index.json is the only copy in git: it pins every
// archive's path, digest, size and the release that holds it. Committed, the archives made a
// clone 1.2 GB of history and 2 GB of checkout, nearly all of it superseded attempts that the
// qualification rules require us to keep (and CI to rederive) but no build needs.
//
//   node scripts/terminfo/evidence-store.mjs fetch [<path prefix> ...]
//       Downloads every indexed archive (or those under the prefixes) that is missing or differs,
//       to its original path, and checks its size and digest before it lands there.
//   node scripts/terminfo/evidence-store.mjs verify [--require-all] [<path prefix> ...]
//       Checks the archives on disk against the index; --require-all also fails on missing ones.
//   node scripts/terminfo/evidence-store.mjs publish [--release <tag>] <archive> ...
//       Uploads new archives with `gh` and pins them in the index. A pinned path never changes
//       digest: a retained raw run is immutable.
//   node scripts/terminfo/evidence-store.mjs adopt [--release <tag>]
//       For a branch that still commits archives (or just merged main): publishes and untracks
//       them, then fetches every pinned archive missing from disk. One command per branch.
//   node scripts/terminfo/evidence-store.mjs audit
//       Checks through the GitHub API, without downloading, that every indexed archive is still in
//       its release with the pinned size and SHA-256 (nightly.yml runs it).
//   node scripts/terminfo/evidence-store.mjs check-tracked
//       Fails if git tracks an archive under docs/qa again.
//
// Requires Node 20 or newer; publish also needs an authenticated `gh`.
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { createReadStream, createWriteStream, existsSync, mkdirSync, readFileSync, renameSync, rmSync, statSync, writeFileSync, copyFileSync, mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, posix, relative, resolve, sep, win32 } from 'node:path';
import { Readable, Transform } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { fileURLToPath } from 'node:url';

export const INDEX_PATH = 'docs/qa/evidence-index.json';
export const EVIDENCE_ROOT = 'docs/qa/';
export const SCHEMA_VERSION = 1;
// GitHub allows 1000 assets per release; stop short so a month's release never hits the wall mid-batch.
export const MAX_ASSETS_PER_RELEASE = 950;
const SHA256 = /^[0-9a-f]{64}$/;
const RELEASE_TAG = /^qa-evidence-\d{4}-\d{2}$/;
const DEFAULT_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
// Code-unit order: the index's key order must not depend on the machine's locale.
const byCodeUnit = (a, b) => (a < b ? -1 : Number(a > b));

export class EvidenceError extends Error {}
const check = (condition, message) => { if (!condition) throw new EvidenceError(message); };

export function releaseTagFor(date = new Date()) {
    return `qa-evidence-${date.getUTCFullYear()}-${String(date.getUTCMonth() + 1).padStart(2, '0')}`;
}

export function assetName(sha256) { return `${sha256}.zip`; }

export function validateIndex(index) {
    check(index && typeof index === 'object' && !Array.isArray(index), 'evidence index is not an object');
    check(index.schemaVersion === SCHEMA_VERSION, `evidence index schemaVersion must be ${SCHEMA_VERSION}`);
    check(typeof index.repository === 'string' && /^[\w.-]+\/[\w.-]+$/.test(index.repository), 'evidence index repository must be owner/name');
    check(index.files && typeof index.files === 'object' && !Array.isArray(index.files), 'evidence index files must be an object');
    for (const [path, entry] of Object.entries(index.files)) {
        check(path.startsWith(EVIDENCE_ROOT) && path.endsWith('.zip'), `${path}: indexed paths must be .zip files under ${EVIDENCE_ROOT}`);
        check(!path.includes('\\') && !path.split('/').some(part => part === '' || part === '.' || part === '..'), `${path}: not a normalized relative path`);
        check(entry && SHA256.test(entry.sha256), `${path}: sha256 must be 64 lowercase hex digits`);
        check(Number.isSafeInteger(entry.size) && entry.size > 0, `${path}: size must be a positive integer`);
        check(RELEASE_TAG.test(entry.release), `${path}: release must look like qa-evidence-YYYY-MM`);
    }
    return index;
}

export function loadIndex(root = DEFAULT_ROOT) {
    return validateIndex(JSON.parse(readFileSync(join(root, INDEX_PATH), 'utf8')));
}

export function indexText(index) {
    const files = Object.fromEntries(Object.keys(index.files).sort(byCodeUnit).map(path => {
        const { sha256, size, release } = index.files[path];
        return [path, { sha256, size, release }];
    }));
    return JSON.stringify({ schemaVersion: index.schemaVersion, repository: index.repository, files }, null, 2) + '\n';
}

export function writeIndex(root, index) {
    validateIndex(index);
    writeFileSync(join(root, INDEX_PATH), indexText(index));
}

function selected(index, prefixes) {
    const wanted = prefixes.map(p => p.replaceAll('\\', '/').replace(/^\.\//, ''));
    // A prefix that names nothing is a mistake (a typo, a renamed publication), not an empty request.
    for (const prefix of wanted) check(Object.keys(index.files).some(path => path.startsWith(prefix)), `no indexed archive is under ${prefix}`);
    return Object.entries(index.files).filter(([path]) => wanted.length === 0 || wanted.some(p => path.startsWith(p)));
}

export async function digestFile(file) {
    const hash = createHash('sha256');
    await pipeline(createReadStream(file), hash);
    return hash.digest('hex');
}

/** 'ok', 'missing' or 'differs' for one indexed archive on disk. */
export async function localState(root, path, entry) {
    const file = join(root, path);
    if (!existsSync(file)) return 'missing';
    if (statSync(file).size !== entry.size) return 'differs';
    return (await digestFile(file)) === entry.sha256 ? 'ok' : 'differs';
}

export function defaultBaseUrl(index) {
    return process.env.NTILDE_QA_EVIDENCE_BASE_URL || `https://github.com/${index.repository}/releases/download`;
}

async function downloadOne({ root, path, entry, baseUrl, fetchImpl }) {
    const url = `${baseUrl}/${entry.release}/${assetName(entry.sha256)}`;
    const file = join(root, path), partial = `${file}.partial`;
    mkdirSync(dirname(file), { recursive: true });
    const response = await fetchImpl(url, { redirect: 'follow' });
    check(response.ok && response.body, `${path}: download failed (${response.status}) from ${url}`);
    const hash = createHash('sha256');
    let size = 0;
    const tap = new Transform({ transform(chunk, _encoding, done) { size += chunk.length; hash.update(chunk); done(null, chunk); } });
    try {
        await pipeline(Readable.fromWeb(response.body), tap, createWriteStream(partial));
        const sha256 = hash.digest('hex');
        check(size === entry.size, `${path}: downloaded ${size} bytes, index pins ${entry.size}`);
        check(sha256 === entry.sha256, `${path}: downloaded sha256 ${sha256}, index pins ${entry.sha256}`);
        renameSync(partial, file);
    } finally {
        rmSync(partial, { force: true });
    }
}

async function withRetries(attempts, action) {
    for (let attempt = 1; ; attempt++) {
        try { return await action(); } catch (error) { // NOSONAR - a retry must wait for the attempt before it
            // A digest or size mismatch is the asset itself, not the network: retrying would only repeat it.
            if (attempt >= attempts || (error instanceof EvidenceError && !/download failed/.test(error.message))) throw error;
            await new Promise(done => setTimeout(done, 500 * 2 ** (attempt - 1))); // NOSONAR - backoff between attempts
        }
    }
}

export async function fetchEvidence({ root = DEFAULT_ROOT, prefixes = [], baseUrl, fetchImpl = globalThis.fetch, jobs = 8, attempts = 3, log = () => {} } = {}) {
    const index = loadIndex(root), base = baseUrl ?? defaultBaseUrl(index);
    const queue = selected(index, prefixes);
    const result = { present: 0, downloaded: 0, bytes: 0 };
    let next = 0;
    async function worker() {
        while (next < queue.length) {
            const [path, entry] = queue[next++];
            // NOSONAR below: each worker takes one archive at a time; the parallelism is across workers.
            if (await localState(root, path, entry) === 'ok') { result.present++; continue; } // NOSONAR
            await withRetries(attempts, () => downloadOne({ root, path, entry, baseUrl: base, fetchImpl })); // NOSONAR
            result.downloaded++; result.bytes += entry.size;
            log(`fetched ${path}`);
        }
    }
    await Promise.all(Array.from({ length: Math.max(1, Math.min(jobs, queue.length)) }, worker));
    return result;
}

export async function verifyEvidence({ root = DEFAULT_ROOT, prefixes = [], requireAll = false } = {}) {
    const index = loadIndex(root), problems = [];
    let ok = 0, missing = 0;
    for (const [path, entry] of selected(index, prefixes)) {
        const state = await localState(root, path, entry); // NOSONAR - one archive hashed at a time keeps disk reads bounded
        if (state === 'ok') ok++;
        else if (state === 'missing') { missing++; if (requireAll) problems.push(`${path}: missing`); }
        else problems.push(`${path}: differs from its pinned sha256 ${entry.sha256}`);
    }
    return { ok, missing, problems };
}

export function defaultApiUrl() {
    return process.env.NTILDE_QA_EVIDENCE_API_URL || 'https://api.github.com';
}

async function listReleaseAssets({ apiUrl, repository, release, fetchImpl, token }) {
    const headers = { accept: 'application/vnd.github+json', 'user-agent': 'qa-evidence-audit', ...(token ? { authorization: `Bearer ${token}` } : {}) };
    const get = async url => {
        const response = await fetchImpl(url, { headers });
        if (response.status === 404) return null;
        check(response.ok, `GitHub API ${response.status} for ${url}`);
        return response.json();
    };
    const meta = await get(`${apiUrl}/repos/${repository}/releases/tags/${release}`);
    if (meta === null) return null;
    const assets = new Map();
    for (let page = 1; ; page++) {
        const batch = await get(`${apiUrl}/repos/${repository}/releases/${meta.id}/assets?per_page=100&page=${page}`);
        for (const asset of batch ?? []) assets.set(asset.name, asset);
        if (!batch || batch.length < 100) return assets;
    }
}

/**
 * Checks, without downloading, that every indexed archive still exists in its release with the
 * pinned size and with GitHub's own SHA-256 of the stored bytes. The index is a fingerprint, not a
 * copy: a deleted asset can only be restored from git history (archives committed before the
 * move) or another copy, so this runs nightly to notice while one still exists.
 */
export async function auditEvidence({ root = DEFAULT_ROOT, apiUrl = defaultApiUrl(), fetchImpl = globalThis.fetch, token = process.env.GITHUB_TOKEN || process.env.GH_TOKEN } = {}) {
    const index = loadIndex(root), problems = [], releases = new Map();
    for (const entry of Object.values(index.files)) {
        if (!releases.has(entry.release)) releases.set(entry.release, await listReleaseAssets({ apiUrl, repository: index.repository, release: entry.release, fetchImpl, token })); // NOSONAR - one listing per distinct release
    }
    let ok = 0;
    for (const [path, entry] of Object.entries(index.files)) {
        const assets = releases.get(entry.release);
        if (assets === null) { problems.push(`${path}: release ${entry.release} does not exist`); continue; }
        const asset = assets.get(assetName(entry.sha256));
        if (!asset) problems.push(`${path}: ${entry.release}/${assetName(entry.sha256)} is missing`);
        else if (asset.state !== 'uploaded') problems.push(`${path}: ${entry.release}/${asset.name} is ${asset.state}, not uploaded`);
        else if (asset.size !== entry.size) problems.push(`${path}: asset holds ${asset.size} bytes, index pins ${entry.size}`);
        // Without GitHub's digest a same-size replacement would pass, so a missing digest is a problem too.
        else if (!asset.digest) problems.push(`${path}: ${entry.release}/${asset.name} reports no digest to compare with sha256:${entry.sha256}`);
        else if (asset.digest !== `sha256:${entry.sha256}`) problems.push(`${path}: asset digest ${asset.digest}, index pins sha256:${entry.sha256}`);
        else ok++;
    }
    return { ok, problems };
}

/**
 * Absolute executables, so no PATH lookup decides what runs (the repository's convention, see
 * scripts/terminfo/runtime.mjs). NTILDE_TERMINFO_GIT_EXECUTABLE and NTILDE_QA_EVIDENCE_GH_EXECUTABLE
 * override the default locations.
 */
const DEFAULT_GIT = { win32: [String.raw`C:\Program Files\Git\cmd\git.exe`], other: ['/usr/bin/git'] };
const DEFAULT_GH = { win32: [String.raw`C:\Program Files\GitHub CLI\gh.exe`], other: ['/opt/homebrew/bin/gh', '/usr/local/bin/gh', '/usr/bin/gh'] };

function absoluteExecutable(name, variable, defaults, environment, platform, exists) {
    const configured = environment[variable];
    const family = platform === 'win32' ? 'win32' : 'other';
    const candidates = configured === undefined ? defaults[family] : [configured];
    const paths = platform === 'win32' ? win32 : posix;
    check(candidates.every(path => paths.isAbsolute(path)), `${variable} must be an absolute executable path`);
    const found = candidates.find(path => exists(path));
    check(found !== undefined, `no ${name} at ${candidates.join(' or ')}; set ${variable} to an absolute ${name} executable`);
    return found;
}

export function gitExecutable(environment = process.env, platform = process.platform, exists = existsSync) {
    return absoluteExecutable('git', 'NTILDE_TERMINFO_GIT_EXECUTABLE', DEFAULT_GIT, environment, platform, exists);
}

export function ghExecutable(environment = process.env, platform = process.platform, exists = existsSync) {
    return absoluteExecutable('gh', 'NTILDE_QA_EVIDENCE_GH_EXECUTABLE', DEFAULT_GH, environment, platform, exists);
}

function git(root, args) {
    const run = spawnSync(gitExecutable(), args, { cwd: root, encoding: 'utf8', windowsHide: true, maxBuffer: 64 * 1024 * 1024 });
    check(run.status === 0, `git ${args.join(' ')} failed: ${run.stderr || run.error}`);
    return run.stdout;
}

export function trackedArchives(root = DEFAULT_ROOT) {
    // A plain git pathspec's `*` also matches `/`, so this one pattern covers every depth.
    return git(root, ['ls-files', '-z', '--', `${EVIDENCE_ROOT}*.zip`])
        .split('\0').filter(Boolean).sort(byCodeUnit);
}

/**
 * The index entries publishing `files` would add. Refuses anything outside docs/qa, anything git
 * tracks (unless `allowTracked`, which only adopt uses: it untracks after publishing), and a pinned
 * path whose bytes changed. An already-pinned identical archive is skipped.
 */
export async function planPublish({ root = DEFAULT_ROOT, files, release, index = loadIndex(root), allowTracked = false }) {
    check(RELEASE_TAG.test(release), `release must look like qa-evidence-YYYY-MM, not ${release}`);
    const tracked = new Set(trackedArchives(root)), plan = [];
    for (const file of files) {
        const absolute = resolve(root, file), path = relative(root, absolute).split(sep).join('/');
        check(path.startsWith(EVIDENCE_ROOT) && path.endsWith('.zip'), `${file}: only .zip archives under ${EVIDENCE_ROOT} are published`);
        check(existsSync(absolute), `${path}: no such file`);
        check(allowTracked || !tracked.has(path), `${path}: git tracks this archive; untrack it (git rm --cached) before publishing`);
        const sha256 = await digestFile(absolute), size = statSync(absolute).size, pinned = index.files[path]; // NOSONAR - one archive hashed at a time
        if (pinned) {
            check(pinned.sha256 === sha256, `${path}: already pinned to ${pinned.sha256}; a retained run is immutable, publish a new path instead`);
            continue;
        }
        plan.push({ path, absolute, sha256, size, release });
    }
    return plan;
}

function gh(args, { allowFailure = false } = {}) {
    const run = spawnSync(ghExecutable(), args, { encoding: 'utf8', windowsHide: true, maxBuffer: 64 * 1024 * 1024 });
    if (!allowFailure) check(run.status === 0, `gh ${args.join(' ')} failed: ${run.stderr || run.error}`);
    return run;
}

/** The release operations publish needs, through `gh`; tests substitute their own. */
export const ghRelease = Object.freeze({
    /** name -> { size, state, digest } for every asset, or null when the release does not exist. */
    list(repository, release) {
        const meta = gh(['api', `repos/${repository}/releases/tags/${release}`, '--jq', '.id'], { allowFailure: true });
        if (meta.status !== 0) {
            check(/HTTP 404|Not Found/i.test(meta.stderr), `gh api releases/tags/${release} failed: ${meta.stderr}`);
            return null;
        }
        const listing = gh(['api', '--paginate', `repos/${repository}/releases/${meta.stdout.trim()}/assets?per_page=100`,
            '--jq', '.[] | [.name, .size, .state, (.digest // "")] | @tsv']).stdout;
        return new Map(listing.split('\n').filter(Boolean).map(line => {
            const [name, size, state, digest] = line.split('\t');
            return [name, { size: Number(size), state, digest: digest || null }];
        }));
    },
    create(repository, release) {
        // A prerelease that is never "latest": the app's updater and the release tooling skip prereleases.
        gh(['release', 'create', release, '--repo', repository, '--prerelease', '--latest=false',
            '--title', `QA evidence ${release.slice('qa-evidence-'.length)}`,
            '--notes', `Retained QA evidence archives, named by SHA-256. ${INDEX_PATH} on main pins each one's path and digest; fetch them with \`node scripts/terminfo/evidence-store.mjs fetch\`.`]);
    },
    /** --clobber replaces an asset an earlier, interrupted upload left behind under the same name. */
    upload(repository, release, file) {
        gh(['release', 'upload', release, file, '--repo', repository, '--clobber']);
    },
});

/** An asset publish may reuse: completely uploaded, with the archive's size and GitHub's digest of its bytes. */
const intact = (asset, item) => asset?.state === 'uploaded' && asset.size === item.size && asset.digest === `sha256:${item.sha256}`;

export async function publishEvidence({ root = DEFAULT_ROOT, files, release = releaseTagFor(), allowTracked = false, releases = ghRelease, log = () => {} }) {
    const index = loadIndex(root), plan = await planPublish({ root, files, release, index, allowTracked });
    if (plan.length === 0) return { uploaded: 0, pinned: 0 };
    let assets = releases.list(index.repository, release);
    if (assets === null) {
        releases.create(index.repository, release);
        assets = new Map();
    }
    // Reuse only an intact asset; anything else under the name (an interrupted upload) is replaced.
    const fresh = [...new Map(plan.filter(p => !intact(assets.get(assetName(p.sha256)), p)).map(p => [p.sha256, p])).values()];
    const added = fresh.filter(p => !assets.has(assetName(p.sha256))).length;
    check(assets.size + added <= MAX_ASSETS_PER_RELEASE, `${release} would hold ${assets.size + added} assets; publish into a new --release`);
    const staging = mkdtempSync(join(tmpdir(), 'qa-evidence-'));
    try {
        for (const item of fresh) {
            const staged = join(staging, assetName(item.sha256));
            copyFileSync(item.absolute, staged);
            releases.upload(index.repository, release, staged);
            log(`uploaded ${item.path} as ${release}/${assetName(item.sha256)}`);
        }
    } finally {
        rmSync(staging, { recursive: true, force: true });
    }
    // Pin nothing the release does not demonstrably hold.
    const after = releases.list(index.repository, release) ?? new Map();
    const broken = plan.filter(item => !intact(after.get(assetName(item.sha256)), item));
    check(broken.length === 0, `the release does not hold these archives intact after upload, so nothing was pinned; run publish again:\n${broken.map(item => item.path).join('\n')}`);
    for (const item of plan) index.files[item.path] = { sha256: item.sha256, size: item.size, release };
    writeIndex(root, index);
    return { uploaded: fresh.length, pinned: plan.length };
}

/**
 * Moves a branch that predates the evidence store onto it: publishes every archive the branch still
 * commits under docs/qa (an archive already pinned with the same bytes needs no upload), untracks
 * them only once they are pinned, then fetches whatever the index pins that is not on disk, such as
 * the archives a merge from main deleted. A failed publish leaves them tracked, so running adopt
 * again resumes; intact uploads are reused. The archives stay on disk throughout.
 */
export async function adoptEvidence({ root = DEFAULT_ROOT, release = releaseTagFor(), publish = publishEvidence, fetch = fetchEvidence, log = () => {} } = {}) {
    const tracked = trackedArchives(root);
    const published = tracked.length > 0 ? await publish({ root, files: tracked, release, allowTracked: true, log }) : { uploaded: 0, pinned: 0 };
    if (tracked.length > 0) {
        git(root, ['rm', '--cached', '--quiet', '--', ...tracked]);
        log(`untracked ${tracked.length} archive(s); they stay on disk`);
    }
    const fetched = await fetch({ root, log });
    return { untracked: tracked.length, ...published, fetched: fetched.downloaded };
}

async function main(argv) {
    const [command, ...rest] = argv;
    const log = message => console.log(message);
    if (command === 'fetch') {
        const { present, downloaded, bytes } = await fetchEvidence({ prefixes: rest, log });
        console.log(`QA evidence: ${downloaded} fetched (${(bytes / 1048576).toFixed(1)} MiB), ${present} already present.`);
    } else if (command === 'verify') {
        const requireAll = rest.includes('--require-all');
        const { ok, missing, problems } = await verifyEvidence({ prefixes: rest.filter(a => a !== '--require-all'), requireAll });
        console.log(`QA evidence: ${ok} match the index, ${missing} not fetched.`);
        check(problems.length === 0, problems.join('\n'));
    } else if (command === 'publish') {
        const at = rest.indexOf('--release');
        const release = at >= 0 ? rest[at + 1] : releaseTagFor();
        const files = at >= 0 ? rest.filter((_, i) => i !== at && i !== at + 1) : rest;
        check(files.length > 0, 'publish needs at least one archive');
        const { uploaded, pinned } = await publishEvidence({ files, release, log });
        console.log(`QA evidence: ${uploaded} uploaded, ${pinned} newly pinned in ${INDEX_PATH}.`);
    } else if (command === 'adopt') {
        const at = rest.indexOf('--release');
        const { untracked, uploaded, pinned, fetched } = await adoptEvidence({ ...(at >= 0 ? { release: rest[at + 1] } : {}), log });
        console.log(`QA evidence: ${untracked} untracked, ${uploaded} uploaded, ${pinned} newly pinned, ${fetched} fetched. Commit ${INDEX_PATH} and the untracked archives' removal.`);
    } else if (command === 'audit') {
        const { ok, problems } = await auditEvidence();
        check(problems.length === 0, `QA evidence audit: ${problems.length} archive(s) not intact in their release:\n${problems.join('\n')}`);
        console.log(`QA evidence: all ${ok} indexed archives are intact in their releases.`);
    } else if (command === 'check-tracked') {
        const tracked = trackedArchives();
        check(tracked.length === 0, `git tracks ${tracked.length} QA evidence archive(s); publish them with evidence-store.mjs and untrack them:\n${tracked.join('\n')}`);
        console.log('QA evidence: no archive under docs/qa is tracked by git.');
    } else {
        throw new EvidenceError('usage: evidence-store.mjs fetch|verify|publish|adopt|audit|check-tracked [...]');
    }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    try {
        await main(process.argv.slice(2));
    } catch (error) {
        console.error(error instanceof EvidenceError ? error.message : error);
        process.exitCode = 1;
    }
}
