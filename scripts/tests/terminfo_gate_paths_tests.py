#!/usr/bin/env python3
"""Checks ci.yml's terminfo gate: scripts/ci/terminfo-gate-paths.sh, the terminfo_detect job and
what depends on it.

The gate skips the terminfo node tests on a PR that cannot change their result. Its two ways to go
wrong are a skip that should have been a run (a change the tests read going untested, with every
check green) and a terminfo test step nobody gated (the minutes it was meant to save stay spent).
So this proves:
  - the path rule, case by case, against this repository's own terminfo scripts: the always-run
    areas, a file a test names by its path, a file a test reads through its directory, files no
    test reads, and that an empty list and a failed `git grep` both run;
  - that the three terminfo jobs carry the gate, and that every Script self-tests step that runs
    terminfo tests or fetches their evidence skips only on run=false, while the rest of that job
    does not wait on the decision at all;
  - the Unit Tests roll-up's verdict: the terminfo jobs' skips pass only after run=false, and a
    missing decision fails;
  - that terminfo_detect's own script, run on scratch merge commits, writes the rule's decision
    to GITHUB_OUTPUT (run=false only for a pull request changing a file nothing reads), and diffs
    the merge commit against its base with rename detection off.
Then that each of those checks refuses a mutated workflow.
"""
import os
import re
import shutil
import subprocess
import tempfile
from pathlib import Path

from dotnet_gate_paths_tests import jobs, needs, rollup_script

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'scripts/ci/terminfo-gate-paths.sh'
WORKFLOW = ROOT / '.github/workflows/ci.yml'
JOB_GATE = "needs.terminfo_detect.outputs.run == 'true'"
STEP_GATE = "needs.terminfo_detect.outputs.run != 'false'"
MATRIX = """        shard: ${{ fromJSON(needs.terminfo_detect.outputs.run == 'false' && '["rest"]' || '["a","b","c","rest"]') }}\n"""
GATED = ['query_publication_guards', 'terminfo_real_bundle', 'private_clipboard_owned']
# The Script self-tests steps that run terminfo tests or fetch their evidence, each with the whole
# condition it must have: the gate, and `rest` only where the step is a rest-shard check.
TERMINFO_STEP = re.compile(r'node-tests-run\.mjs|node --test|evidence-store\.mjs fetch|terminfo-triage\.py|terminfo-core-report\.py')
EXPECTED_STEPS = {
    'Fetch the retained QA evidence archives': STEP_GATE,
    'Self-test the pinned terminfo triage inventory': f"matrix.shard == 'rest' && {STEP_GATE}",
    'Self-test the pinned Core baseline evidence map': f"matrix.shard == 'rest' && {STEP_GATE}",
    'Self-test terminfo cell observations without a desktop or collector installation': STEP_GATE,
}

CASES = [
    # (changed paths, expected)
    (['scripts/terminfo/routed-input-receipt.mjs'], 'true'),
    (['docs/qa/terminfo/2026-11-11-x/summary.json'], 'true'),
    (['scripts/terminfo-core-report.py'], 'true'),
    (['scripts/build.sh'], 'true'),
    (['scripts/ci/node-tests-durations.json'], 'true'),
    (['package.json'], 'true'),
    (['package-lock.json'], 'true'),
    (['.github/workflows/ci.yml'], 'true'),
    (['.github/workflows/terminfo-linux-launch.yml'], 'true'),
    (['.github/actions/dotnet-sdk/action.yml'], 'true'),
    # Named by a source guard (scripts/terminfo/*.test.mjs) or the triage inventory.
    (['src/Ntilde.VT/AnsiParser.Osc.cs'], 'true'),
    (['src/Ntilde.App/Controls/TerminalPane.Session.cs'], 'true'),
    (['src/Ntilde.VT/TerminalBuffer.cs'], 'true'),
    (['site/scripts/modern-summary.mjs'], 'true'),
    # Read as a directory plus a name: pixels-png.test.mjs builds '.../Golden/shared/' + name + '.png'.
    (['tests/Ntilde.App.Tests/Baselines/Golden/shared/NewSurface.png'], 'true'),
    # Made-up names no terminfo test reads, so a test that starts reading a real file (and names it,
    # as CONTRIBUTING asks) never breaks these cases. detector_problems covers the same in a
    # scratch repository.
    (['src/Ntilde.Rendering/NotReadByTerminfo.cs', 'src/Ntilde.Rendering/AlsoNotRead.cs'], 'false'),
    (['tests/Ntilde.VT.Tests/NotATerminfoInput.cs'], 'false'),
    (['packaging/arch/not-read-by-terminfo.sh'], 'false'),
    (['.github/workflows/not-read-by-terminfo.yml'], 'false'),
    (['site/src/content/posts/x/index.md'], 'false'),
    (['src/Ntilde.Rendering/NotReadByTerminfo.cs', 'scripts/terminfo/x.mjs'], 'true'),
    # Git's quoting of a non-ASCII name: the prefixes cannot see it, so it runs.
    (['"scripts/terminfo/caf\\303\\251.test.mjs"'], 'true'),
    (['"src/Ntilde.Rendering/caf\\303\\251.cs"'], 'true'),
    # Attributes can change a checked-out fixture's bytes without touching the fixture.
    (['tests/Ntilde.App.Tests/Fixtures/Fonts/.gitattributes'], 'true'),
    (['.gitattributes'], 'true'),
    ([], 'true'),
    ([''], 'true'),
]


def find_bash():
    for candidate in (r'C:\Program Files\Git\bin\bash.exe', r'C:\Program Files\Git\usr\bin\bash.exe'):
        if Path(candidate).exists():
            return candidate
    return shutil.which('bash')


def steps(block):
    """The job's steps, each as its text."""
    starts = [m.start() for m in re.finditer(r'^      - ', block, re.M)]
    return [block[s:starts[i + 1] if i + 1 < len(starts) else len(block)] for i, s in enumerate(starts)]


def wiring(text):
    """What is wrong with the gate's wiring in this workflow text, as a list of messages."""
    found = []
    all_jobs = jobs(text)
    detect = all_jobs.get('terminfo_detect')
    if not detect:
        return ['no terminfo_detect job']
    if 'bash scripts/ci/terminfo-gate-paths.sh' not in detect or 'git diff --no-renames --name-only HEAD^1 HEAD' not in detect:
        found.append('terminfo_detect does not decide with terminfo-gate-paths.sh on the merge commit against its base')
    if 'fetch-depth: 2' not in detect:
        found.append('terminfo_detect checks out too little history for HEAD^1')
    if not re.search(r'^    outputs:\n      run: \$\{\{ steps\.detect\.outputs\.run \}\}$', detect, re.M) \
            or not re.search(r'^        id: detect$', detect, re.M):
        found.append('terminfo_detect does not export its detect step\'s decision as its run output')
    if not re.search(r'if \[\[ "\$EVENT_NAME" != "pull_request" \]\]; then\n\s*echo "run=true" >> "\$GITHUB_OUTPUT"', detect):
        found.append('terminfo_detect does not run everything outside pull requests')
    for name in GATED:
        block = all_jobs.get(name, '')
        if 'terminfo_detect' not in needs(block) or re.findall(r'^    if: (.*)$', block, re.M) != [JOB_GATE]:
            found.append(f'{name} does not wait for terminfo_detect and skip only on run=false')
    scripts = all_jobs.get('script_self_tests', '')
    if 'terminfo_detect' not in needs(scripts) or re.findall(r'^    if: (.*)$', scripts, re.M) != ['${{ !cancelled() }}']:
        found.append('script_self_tests must wait for terminfo_detect, run even when it failed, and never skip as a whole')
    if MATRIX not in scripts:
        found.append('script_self_tests does not keep every shard unless terminfo_detect said run=false')
    seen = set()
    for step in steps(scripts):
        commands = '\n'.join(line for line in step.splitlines() if not line.lstrip().startswith('#'))
        condition = re.search(r'^        if: (.*)$', step, re.M)
        condition = condition[1].strip() if condition else ''
        name = re.search(r'name: (.*)', step)
        name = name[1].strip() if name else step[:40]
        if TERMINFO_STEP.search(commands) and 'node_tests_shard_tests.py' not in commands:
            seen.add(name)
            if name not in EXPECTED_STEPS:
                found.append(f'script_self_tests step {name!r} runs terminfo work this test does not know about')
            elif condition != EXPECTED_STEPS[name]:
                found.append(f'script_self_tests step {name!r} has condition {condition!r}, wanted {EXPECTED_STEPS[name]!r}')
        elif 'terminfo_detect' in condition:
            found.append(f'script_self_tests step {name!r} is not terminfo work but skips with it')
    missing = sorted(set(EXPECTED_STEPS) - seen)
    if missing:
        found.append(f'script_self_tests lost its terminfo steps {missing}')
    return found


ROLLUP = [
    # (terminfo, publication, replay, clipboard, passes)
    ('true', 'success', 'success', 'success', True),
    ('false', 'skipped', 'skipped', 'skipped', True),
    ('true', 'skipped', 'skipped', 'skipped', False),   # run=true and the jobs did not run
    ('', 'skipped', 'skipped', 'skipped', False),       # no decision (terminfo_detect failed)
    ('', 'success', 'success', 'success', False),       # no decision, even with everything green
    ('false', 'skipped', 'failure', 'skipped', False),
    ('false', 'success', 'skipped', 'skipped', False),  # a lone skip is not run=false's skip
    ('true', 'success', 'cancelled', 'success', False),
]


def rollup_problems(script, bash):
    found = []
    for terminfo, publication, replay, clipboard, passes in ROLLUP:
        env = {**os.environ, 'dotnet': 'true', 'result': 'success', 'analyzers': 'success', 'scripts': 'success',
               'terminfo': terminfo, 'publication': publication, 'replay': replay, 'clipboard': clipboard}
        ran = subprocess.run([bash, '-c', script], env=env, capture_output=True, text=True)
        if (ran.returncode == 0) != passes:
            found.append(f'roll-up with terminfo={terminfo!r} publication={publication} replay={replay} '
                         f'clipboard={clipboard} {"failed" if passes else "passed"}')
    return found


def detector_script(text):
    """terminfo_detect's run script, as bash would get it."""
    block = jobs(text).get('terminfo_detect', '')
    match = re.search(r'^        run: \|\n((?:          .*\n|\n)+)', block, re.M)
    return '\n'.join(line[10:] for line in match[1].splitlines()) + '\n' if match else ''


def detector_problems(text, bash):
    """Runs terminfo_detect's own script on scratch merge commits and reads what it writes to
    GITHUB_OUTPUT: run=true for a terminfo change and on a push, run=false for a change nothing
    reads. The path cases test the rule alone, so this is what ties its result to the job output."""
    script = detector_script(text)
    if not script:
        return ['terminfo_detect has no run script']
    found = []
    with tempfile.TemporaryDirectory() as tmp:
        env = {**os.environ, 'GIT_CONFIG_GLOBAL': os.devnull, 'GIT_CONFIG_NOSYSTEM': '1',
               'GIT_AUTHOR_NAME': 't', 'GIT_AUTHOR_EMAIL': 't@example.invalid',
               'GIT_COMMITTER_NAME': 't', 'GIT_COMMITTER_EMAIL': 't@example.invalid'}
        repo = Path(tmp) / 'repo'

        def git(*args):
            subprocess.run(['git', *args], cwd=repo, env=env, check=True, capture_output=True)

        (repo / 'scripts/ci').mkdir(parents=True)
        shutil.copy(SCRIPT, repo / 'scripts/ci/terminfo-gate-paths.sh')
        (repo / 'scripts/terminfo').mkdir(parents=True)
        (repo / 'scripts/terminfo/x.test.mjs').write_text("readFileSync('src/Read.cs');\n", encoding='utf-8')
        (repo / 'src').mkdir()
        for name in ('Read.cs', 'Unread.cs'):
            (repo / 'src' / name).write_text('class A { }\n', encoding='utf-8')
        git('init', '-q', '-b', 'main')
        git('add', '-A')
        git('commit', '-q', '-m', 'base')
        for changed, expected in (('src/Unread.cs', 'false'), ('src/Read.cs', 'true')):
            git('checkout', '-q', '-b', f'pr-{expected}', 'main')
            (repo / changed).write_text('class B { }\n', encoding='utf-8')
            git('commit', '-q', '-am', 'change')
            git('checkout', '-q', 'main')
            git('merge', '-q', '--no-ff', '-m', 'merge', f'pr-{expected}')
            for event, want in (('pull_request', expected), ('push', 'true')):
                output = Path(tmp) / 'output'
                output.write_text('', encoding='utf-8')
                ran = subprocess.run([bash, '-c', script], cwd=repo, capture_output=True, text=True,
                                     env={**env, 'EVENT_NAME': event, 'GITHUB_OUTPUT': str(output)})
                got = output.read_text(encoding='utf-8')
                if ran.returncode != 0 or got != f'run={want}\n':
                    found.append(f'terminfo_detect on a {event} changing {changed} wrote {got.strip()!r} (exit {ran.returncode}), wanted run={want}')
            git('reset', '-q', '--hard', 'HEAD^1')
    return found


def outside_repository(bash):
    """A git grep that cannot run (no repository) must not read as "nothing matched"."""
    with tempfile.TemporaryDirectory() as tmp:
        env = {**os.environ, 'GIT_CEILING_DIRECTORIES': str(Path(tmp).parent)}
        ran = subprocess.run([bash, str(SCRIPT)], input='src/x.cs\n', cwd=tmp, env=env, capture_output=True, text=True)
    return [] if ran.stdout == 'run=true\n' else [f'outside a repository the rule said {ran.stdout.strip()!r}']


def main():
    bash = find_bash()
    assert bash, 'bash not found'
    for paths, expected in CASES:
        out = subprocess.run([bash, str(SCRIPT)], input=''.join(p + '\n' for p in paths), cwd=ROOT, capture_output=True, text=True)
        assert out.returncode == 0 and out.stdout == f'run={expected}\n', f'{paths}: {out.stdout!r} (exit {out.returncode}), wanted run={expected}'
    problems = outside_repository(bash)
    assert not problems, problems

    text = WORKFLOW.read_text(encoding='utf-8')
    problems = wiring(text)
    assert not problems, problems
    problems = detector_problems(text, bash)
    assert not problems, problems
    script = rollup_script(text)
    problems = rollup_problems(script, bash)
    assert not problems, problems
    assert '"$py" scripts/tests/terminfo_gate_paths_tests.py' in jobs(text)['script_self_tests'], 'CI runs this test'

    scripts = jobs(text)['script_self_tests']
    detect = jobs(text)['terminfo_detect']
    mutants = {
        'a job output that ignores the step': wiring(text.replace(
            detect, detect.replace('      run: ${{ steps.detect.outputs.run }}\n', "      run: 'false'\n", 1), 1)),
        'a detector that ignores the rule': detector_problems(text.replace(
            detect, detect.replace('echo "$result" >> "$GITHUB_OUTPUT"', 'echo "run=false" >> "$GITHUB_OUTPUT"', 1), 1), bash),
        'a terminfo job without the gate': wiring(text.replace(f'    needs: terminfo_detect\n    if: {JOB_GATE}\n', '', 1)),
        'the node tests without the gate': wiring(text.replace(
            f'      - name: Self-test terminfo cell observations without a desktop or collector installation\n        if: {STEP_GATE}\n',
            '      - name: Self-test terminfo cell observations without a desktop or collector installation\n', 1)),
        'a gated step that can never run': wiring(text.replace(
            f"      - name: Self-test the pinned Core baseline evidence map\n        if: matrix.shard == 'rest' && {STEP_GATE}\n",
            f"      - name: Self-test the pinned Core baseline evidence map\n        if: matrix.shard == 'rest' && {STEP_GATE} && matrix.shard == 'b'\n", 1)),
        'a gate that runs only on true': wiring(text.replace(STEP_GATE, "needs.terminfo_detect.outputs.run == 'true'", 1)),
        'a quick check that skips with it': wiring(text.replace(
            "      - name: Self-test the NuGet cache paths\n        if: matrix.shard == 'rest'\n",
            f"      - name: Self-test the NuGet cache paths\n        if: matrix.shard == 'rest' && {STEP_GATE}\n", 1)),
        'the whole self-test job skipping': wiring(text.replace(scripts, scripts.replace('    if: ${{ !cancelled() }}\n', f'    if: {JOB_GATE}\n', 1), 1)),
        'the self-test job skipping when detection failed': wiring(text.replace(scripts, scripts.replace('    if: ${{ !cancelled() }}\n', '', 1), 1)),
        'a diff that detects renames': wiring(text.replace(
            'changed="$(git diff --no-renames --name-only HEAD^1 HEAD)"\n          echo "Changed files against the base:"\n          echo "$changed"\n          result="$(bash scripts/ci/terminfo-gate-paths.sh',
            'changed="$(git diff --name-only HEAD^1 HEAD)"\n          echo "Changed files against the base:"\n          echo "$changed"\n          result="$(bash scripts/ci/terminfo-gate-paths.sh', 1)),
        'a matrix that drops shards without a decision': wiring(text.replace(
            "needs.terminfo_detect.outputs.run == 'false' && '[\"rest\"]'", "needs.terminfo_detect.outputs.run != 'true' && '[\"rest\"]'", 1)),
        'a roll-up that passes any terminfo skip': rollup_problems(script.replace('if [ "$terminfo" = false ] && ', 'if ', 1), bash),
        'a roll-up without a decision check': rollup_problems(script.replace('[ "$terminfo" = true ] || [ "$terminfo" = false ] ||', 'true ||', 1), bash),
    }
    # A mutation that did not apply leaves the text valid, so it shows up here as accepted too.
    accepted = [label for label, found in mutants.items() if not found]
    assert not accepted, f'accepted: {accepted}'
    print(f'{len(CASES)} path cases, 4 detector runs, {len(GATED)} gated jobs, {len(ROLLUP)} roll-up verdicts; {len(mutants)} refusals passed')


if __name__ == '__main__':
    main()
