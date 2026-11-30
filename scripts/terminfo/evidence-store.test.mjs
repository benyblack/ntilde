import { strict as assert } from 'node:assert';
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync, existsSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { after, before, test } from 'node:test';
import {
    EvidenceError, INDEX_PATH, adoptEvidence, auditEvidence, fetchEvidence, publishEvidence, ghExecutable, gitExecutable, indexText, loadIndex, planPublish, releaseTagFor, trackedArchives, validateIndex, verifyEvidence, writeIndex,
} from './evidence-store.mjs';

const sha = bytes => createHash('sha256').update(bytes).digest('hex');
const RELEASE = 'qa-evidence-2026-11';
const archives = {
    'docs/qa/terminfo/batch-a/owned-run.zip': Buffer.from('owned run A'),
    'docs/qa/terminfo/batch-a/superseded/attempt-1.zip': Buffer.from('attempt one, kept for the record'),
    'docs/qa/terminfo/batch-b/owned-run.zip': Buffer.from('owned run B'),
};
const served = new Map(), requests = [];
let server, baseUrl;
// The GitHub API's view of the release, derived from `served` unless a test overrides an asset.
const assetOverrides = new Map();
function api(url) {
    if (!url.startsWith('/api/')) return undefined;
    if (url === `/api/repos/example/repo/releases/tags/${RELEASE}`) return { id: 7 };
    const page = /^\/api\/repos\/example\/repo\/releases\/7\/assets\?per_page=100&page=(\d+)$/.exec(url);
    if (!page) return null;
    const all = [...served].map(([key, bytes]) => {
        const name = key.slice(RELEASE.length + 2);
        return { name, size: bytes.length, state: 'uploaded', digest: `sha256:${sha(bytes)}`, ...assetOverrides.get(name) };
    }).filter(asset => !asset.deleted);
    return all.slice((page[1] - 1) * 100, page[1] * 100);
}

before(async () => {
    for (const bytes of Object.values(archives)) served.set(`/${RELEASE}/${sha(bytes)}.zip`, bytes);
    server = createServer((request, response) => {
        requests.push(request.url);
        const json = api(request.url);
        if (json !== undefined) {
            response.writeHead(json === null ? 404 : 200, { 'content-type': 'application/json' });
            response.end(JSON.stringify(json ?? { message: 'Not Found' }));
            return;
        }
        const bytes = served.get(request.url);
        if (!bytes) { response.writeHead(404); response.end(); return; }
        response.writeHead(200, { 'content-length': bytes.length });
        response.end(bytes);
    });
    await new Promise(done => server.listen(0, '127.0.0.1', done));
    baseUrl = `http://127.0.0.1:${server.address().port}`;
});
after(() => server.close());

function repo({ git = false } = {}) {
    const root = mkdtempSync(join(tmpdir(), 'evidence-store-'));
    mkdirSync(join(root, 'docs', 'qa'), { recursive: true });
    const files = Object.fromEntries(Object.entries(archives).map(([path, bytes]) => [path, { sha256: sha(bytes), size: bytes.length, release: RELEASE }]));
    writeIndex(root, { schemaVersion: 1, repository: 'example/repo', files });
    if (git) {
        for (const args of [['init', '-q'], ['config', 'user.email', 't@example.invalid'], ['config', 'user.name', 't'], ['config', 'commit.gpgsign', 'false']]) {
            assert.equal(spawnSync(gitExecutable(), args, { cwd: root, windowsHide: true }).status, 0);
        }
    }
    return root;
}
const put = (root, path, bytes) => { mkdirSync(dirname(join(root, path)), { recursive: true }); writeFileSync(join(root, path), bytes); };

test('fetch puts every indexed archive back at its path, verified, and skips the ones already there', async () => {
    const root = repo();
    try {
        put(root, 'docs/qa/terminfo/batch-b/owned-run.zip', archives['docs/qa/terminfo/batch-b/owned-run.zip']);
        requests.length = 0;
        const result = await fetchEvidence({ root, baseUrl, jobs: 2 });
        assert.deepEqual({ downloaded: result.downloaded, present: result.present }, { downloaded: 2, present: 1 });
        for (const [path, bytes] of Object.entries(archives)) assert.deepEqual(readFileSync(join(root, path)), bytes, path);
        assert.ok(!requests.some(url => url.includes(sha(archives['docs/qa/terminfo/batch-b/owned-run.zip']))), 'a present archive is not downloaded again');
        assert.deepEqual(await verifyEvidence({ root, requireAll: true }), { ok: 3, missing: 0, problems: [] });
    } finally { rmSync(root, { recursive: true, force: true }); }
});

test('fetch honours path prefixes', async () => {
    const root = repo();
    try {
        const result = await fetchEvidence({ root, baseUrl, prefixes: ['docs/qa/terminfo/batch-a/'] });
        assert.equal(result.downloaded, 2);
        assert.ok(!existsSync(join(root, 'docs/qa/terminfo/batch-b/owned-run.zip')));
        assert.deepEqual(await verifyEvidence({ root }), { ok: 2, missing: 1, problems: [] });
        assert.equal((await verifyEvidence({ root, requireAll: true })).problems.length, 1);
        await assert.rejects(fetchEvidence({ root, baseUrl, prefixes: ['docs/qa/terminfo/batch-z/'] }), /no indexed archive is under docs\/qa\/terminfo\/batch-z\//);
    } finally { rmSync(root, { recursive: true, force: true }); }
});

test('fetch replaces a local archive that differs from its pin', async () => {
    const root = repo(), path = 'docs/qa/terminfo/batch-a/owned-run.zip';
    try {
        put(root, path, Buffer.from('owned run Z'));
        assert.match((await verifyEvidence({ root })).problems[0], /differs from its pinned sha256/);
        await fetchEvidence({ root, baseUrl, prefixes: [path] });
        assert.deepEqual(readFileSync(join(root, path)), archives[path]);
    } finally { rmSync(root, { recursive: true, force: true }); }
});

test('fetch refuses an asset whose bytes do not match the pin and leaves nothing behind', async () => {
    const root = repo(), path = 'docs/qa/terminfo/batch-a/owned-run.zip', key = `/${RELEASE}/${sha(archives[path])}.zip`;
    served.set(key, Buffer.from('tampered!!!'));
    try {
        await assert.rejects(fetchEvidence({ root, baseUrl, prefixes: [path], attempts: 1 }), error => error instanceof EvidenceError && /sha256/.test(error.message));
        assert.ok(!existsSync(join(root, path)) && !existsSync(join(root, `${path}.partial`)));
    } finally { served.set(key, archives[path]); rmSync(root, { recursive: true, force: true }); }
});

test('fetch reports a missing asset after its retries', async () => {
    const root = repo(), path = 'docs/qa/terminfo/batch-b/owned-run.zip', key = `/${RELEASE}/${sha(archives[path])}.zip`;
    served.delete(key);
    try {
        await assert.rejects(fetchEvidence({ root, baseUrl, prefixes: [path], attempts: 2 }), /download failed \(404\)/);
    } finally { served.set(key, archives[path]); rmSync(root, { recursive: true, force: true }); }
});

test('audit finds every indexed asset intact, and names a deleted, resized or re-hashed one', async () => {
    const root = repo(), apiUrl = `${baseUrl}/api`;
    const name = path => `${sha(archives[path])}.zip`;
    try {
        assert.deepEqual(await auditEvidence({ root, apiUrl, token: '' }), { ok: 3, problems: [] });
        assetOverrides.set(name('docs/qa/terminfo/batch-a/owned-run.zip'), { deleted: true });
        assetOverrides.set(name('docs/qa/terminfo/batch-b/owned-run.zip'), { size: 1 });
        assetOverrides.set(name('docs/qa/terminfo/batch-a/superseded/attempt-1.zip'), { digest: `sha256:${'0'.repeat(64)}` });
        const { ok, problems } = await auditEvidence({ root, apiUrl, token: '' });
        assert.equal(ok, 0);
        assert.deepEqual(problems.map(p => p.replace(/: .*/, '') + ': ' + /missing|bytes|digest/.exec(p)[0]), [
            'docs/qa/terminfo/batch-a/owned-run.zip: missing',
            'docs/qa/terminfo/batch-a/superseded/attempt-1.zip: digest',
            'docs/qa/terminfo/batch-b/owned-run.zip: bytes',
        ]);
        const gone = repo();
        writeIndex(gone, { ...loadIndex(gone), files: { 'docs/qa/x.zip': { sha256: 'a'.repeat(64), size: 1, release: 'qa-evidence-2026-12' } } });
        assert.match((await auditEvidence({ root: gone, apiUrl, token: '' })).problems[0], /release qa-evidence-2026-12 does not exist/);
        assetOverrides.clear();
        assetOverrides.set(name('docs/qa/terminfo/batch-b/owned-run.zip'), { digest: null });
        assert.deepEqual((await auditEvidence({ root, apiUrl, token: '' })).problems, [
            `docs/qa/terminfo/batch-b/owned-run.zip: ${RELEASE}/${name('docs/qa/terminfo/batch-b/owned-run.zip')} reports no digest to compare with sha256:${sha(archives['docs/qa/terminfo/batch-b/owned-run.zip'])}`,
        ], 'a same-size asset without a digest does not pass');
        rmSync(gone, { recursive: true, force: true });
    } finally { assetOverrides.clear(); rmSync(root, { recursive: true, force: true }); }
});

test('the index is validated and written in a stable order', () => {
    const good = { schemaVersion: 1, repository: 'o/r', files: { 'docs/qa/b.zip': { sha256: 'b'.repeat(64), size: 1, release: RELEASE }, 'docs/qa/a.zip': { sha256: 'a'.repeat(64), size: 2, release: RELEASE } } };
    assert.deepEqual(Object.keys(JSON.parse(indexText(good)).files), ['docs/qa/a.zip', 'docs/qa/b.zip']);
    const bad = changes => () => validateIndex({ ...good, files: { 'docs/qa/a.zip': { sha256: 'a'.repeat(64), size: 2, release: RELEASE, ...changes.entry } }, ...changes.top });
    assert.throws(bad({ entry: { sha256: 'A'.repeat(64) } }), /sha256/);
    assert.throws(bad({ entry: { size: 0 } }), /size/);
    assert.throws(bad({ entry: { release: 'v1.0.0' } }), /release/);
    assert.throws(() => validateIndex({ ...good, files: { 'src/a.zip': good.files['docs/qa/a.zip'] } }), /under docs\/qa/);
    assert.throws(() => validateIndex({ ...good, files: { 'docs/qa/../x.zip': good.files['docs/qa/a.zip'] } }), /normalized/);
    assert.throws(() => validateIndex({ ...good, schemaVersion: 2 }), /schemaVersion/);
});

test('release tags are monthly in UTC', () => {
    assert.equal(releaseTagFor(new Date('2026-11-30T23:59:59Z')), 'qa-evidence-2026-11');
    assert.equal(releaseTagFor(new Date('2027-01-01T00:00:00Z')), 'qa-evidence-2027-01');
});

test('publishing plans only new untracked archives and never re-pins a changed one', async () => {
    const root = repo({ git: true });
    try {
        const pinned = 'docs/qa/terminfo/batch-a/owned-run.zip', fresh = 'docs/qa/terminfo/batch-c/owned-run.zip';
        put(root, pinned, archives[pinned]);
        put(root, fresh, Buffer.from('owned run C'));
        const plan = await planPublish({ root, files: [pinned, fresh], release: 'qa-evidence-2026-12' });
        assert.deepEqual(plan.map(p => [p.path, p.sha256, p.size]), [[fresh, sha(Buffer.from('owned run C')), 11]]);

        put(root, pinned, Buffer.from('rewritten run'));
        await assert.rejects(planPublish({ root, files: [pinned], release: RELEASE }), /immutable/);
        await assert.rejects(planPublish({ root, files: ['README.zip'], release: RELEASE }), /under docs\/qa/);
        await assert.rejects(planPublish({ root, files: [fresh], release: 'latest' }), /qa-evidence-YYYY-MM/);

        assert.equal(spawnSync(gitExecutable(), ['add', fresh], { cwd: root, windowsHide: true }).status, 0);
        assert.deepEqual(trackedArchives(root), [fresh]);
        await assert.rejects(planPublish({ root, files: [fresh], release: RELEASE }), /git tracks this archive/);
    } finally { rmSync(root, { recursive: true, force: true }); }
});

test('publish replaces an interrupted upload, reuses an intact one and pins only what the release holds', async () => {
    const root = repo({ git: true }), release = 'qa-evidence-2026-12';
    const c = 'docs/qa/terminfo/batch-c/owned-run.zip', d = 'docs/qa/terminfo/batch-d/owned-run.zip';
    const bytes = { [c]: Buffer.from('owned run C'), [d]: Buffer.from('owned run D, longer') };
    const asset = path => ({ size: bytes[path].length, state: 'uploaded', digest: `sha256:${sha(bytes[path])}` });
    try {
        for (const path of [c, d]) put(root, path, bytes[path]);
        const stored = new Map([[`${sha(bytes[c])}.zip`, asset(c)], [`${sha(bytes[d])}.zip`, { size: 0, state: 'starter', digest: null }]]);
        const uploads = [];
        let breakUpload = false;
        const releases = {
            list: () => new Map(stored),
            create: () => assert.fail('the release exists'),
            upload: (_repository, _release, file) => {
                const name = file.split(/[\\/]/).pop(), content = readFileSync(file);
                uploads.push(name);
                stored.set(name, breakUpload ? { size: 0, state: 'starter', digest: null } : { size: content.length, state: 'uploaded', digest: `sha256:${sha(content)}` });
            },
        };
        breakUpload = true;
        await assert.rejects(publishEvidence({ root, files: [c, d], release, releases }), /does not hold these archives intact[\s\S]*batch-d/);
        assert.deepEqual(uploads, [`${sha(bytes[d])}.zip`], 'the intact C is reused; the interrupted D is uploaded again');
        assert.equal(loadIndex(root).files[d], undefined, 'nothing is pinned while the release lacks D');

        breakUpload = false; uploads.length = 0;
        assert.deepEqual(await publishEvidence({ root, files: [c, d], release, releases }), { uploaded: 1, pinned: 2 });
        assert.deepEqual(uploads, [`${sha(bytes[d])}.zip`]);
        assert.deepEqual(loadIndex(root).files[d], { sha256: sha(bytes[d]), size: bytes[d].length, release });
    } finally { rmSync(root, { recursive: true, force: true }); }
});

test('adopt untracks the branch\'s archives, hands them to publish and fetches what a merge removed', async () => {
    const root = repo({ git: true });
    try {
        const own = 'docs/qa/terminfo/batch-c/owned-run.zip', fromMain = 'docs/qa/terminfo/batch-b/owned-run.zip';
        put(root, own, Buffer.from('owned run C'));
        assert.equal(spawnSync(gitExecutable(), ['add', own], { cwd: root, windowsHide: true }).status, 0);
        const calls = [];
        const failing = async () => { throw new EvidenceError('upload interrupted'); };
        await assert.rejects(adoptEvidence({ root, publish: failing, fetch: options => fetchEvidence({ ...options, baseUrl }) }), /upload interrupted/);
        assert.deepEqual(trackedArchives(root), [own], 'a failed publish leaves the archive tracked, so adopt can resume');

        const publish = async ({ files, release, allowTracked }) => { calls.push({ files, release, allowTracked, tracked: trackedArchives(root) }); return { uploaded: 1, pinned: 1 }; };
        const result = await adoptEvidence({ root, release: 'qa-evidence-2026-12', publish, fetch: options => fetchEvidence({ ...options, baseUrl }) });
        assert.deepEqual(calls, [{ files: [own], release: 'qa-evidence-2026-12', allowTracked: true, tracked: [own] }], 'publish runs while the archive is still tracked');
        assert.deepEqual(trackedArchives(root), [], 'untracked only after publishing succeeded');
        assert.deepEqual(result, { untracked: 1, uploaded: 1, pinned: 1, fetched: 3 });
        assert.ok(existsSync(join(root, own)), 'the branch\'s own archive stays on disk');
        assert.deepEqual(readFileSync(join(root, fromMain)), archives[fromMain]);

        calls.length = 0;
        assert.deepEqual(await adoptEvidence({ root, publish, fetch: options => fetchEvidence({ ...options, baseUrl }) }), { untracked: 0, uploaded: 0, pinned: 0, fetched: 0 });
        assert.deepEqual(calls, [], 'nothing tracked, nothing published');
    } finally { rmSync(root, { recursive: true, force: true }); }
});

test('git and gh run from absolute paths only, never a PATH lookup', () => {
    const on = (...present) => path => present.includes(path);
    assert.equal(gitExecutable({}, 'linux', on('/usr/bin/git')), '/usr/bin/git');
    assert.equal(gitExecutable({}, 'win32', on('C:\\Program Files\\Git\\cmd\\git.exe')), 'C:\\Program Files\\Git\\cmd\\git.exe');
    assert.equal(gitExecutable({ NTILDE_TERMINFO_GIT_EXECUTABLE: '/opt/git/bin/git' }, 'darwin', on('/opt/git/bin/git')), '/opt/git/bin/git');
    assert.throws(() => gitExecutable({ NTILDE_TERMINFO_GIT_EXECUTABLE: 'git' }, 'linux', () => true), /must be an absolute/);
    assert.throws(() => gitExecutable({}, 'linux', () => false), /no git at \/usr\/bin\/git; set NTILDE_TERMINFO_GIT_EXECUTABLE/);
    assert.equal(ghExecutable({}, 'darwin', on('/usr/local/bin/gh', '/usr/bin/gh')), '/usr/local/bin/gh', 'the first present default wins');
    assert.equal(ghExecutable({}, 'win32', on('C:\\Program Files\\GitHub CLI\\gh.exe')), 'C:\\Program Files\\GitHub CLI\\gh.exe');
    assert.throws(() => ghExecutable({ NTILDE_QA_EVIDENCE_GH_EXECUTABLE: 'gh.exe' }, 'win32', () => true), /must be an absolute/);
    assert.throws(() => ghExecutable({}, 'linux', () => false), /no gh at .*NTILDE_QA_EVIDENCE_GH_EXECUTABLE/);
});

test('the repository index is valid and git tracks no archive it pins', () => {
    const index = loadIndex();
    assert.ok(Object.keys(index.files).length > 0);
    assert.equal(readFileSync(join(dirname(dirname(import.meta.dirname)), INDEX_PATH), 'utf8').replaceAll('\r\n', '\n'), indexText(index), 'the index is in its canonical, locale-independent order');
    assert.deepEqual(trackedArchives(), [], `git tracks archives under docs/qa; see ${INDEX_PATH}`);
});
