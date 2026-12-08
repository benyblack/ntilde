import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import { createInboxExtension } from "./ntilde-inbox.js";

const sessionId = "8dba91eb-01a0-4ba8-a528-cca5daefe5f0";
const secondSessionId = "de856ae8-1de3-4925-af82-44ce4bfb993d";
const questionId = "f7f0e2be-a5ca-43de-8ea4-33881a6d9fc6";
const sampleQuestion = "Continue with the Zürich project?";
const cwd = "/home/node/projects/Continue Work";
const sign = body => createHash("sha256").update(body).update(":fixture-token").digest("hex");

function open(branch = [], config = {}) {
    let activeBranch = branch;
    let activeId = sessionId;
    const handlers = {};
    const commands = {};
    const tools = {};
    const reports = [];
    const notes = [];
    const drafts = [];
    const context = {
        mode: "tui",
        cwd,
        isIdle: () => !config.busy,
        sessionManager: {
            getBranch: () => activeBranch,
            getSessionId: () => activeId,
            getSessionFile: () => "/mnt/pi/conversation.jsonl",
            getCwd: () => cwd,
        },
        ui: {
            notify: message => notes.push(message),
            setStatus: () => {},
            setEditorText: text => drafts.push(text),
        },
    };
    const pi = {
        on: (name, handler) => { handlers[name] = handler; },
        registerCommand: (name, options) => { commands[name] = options.handler; },
        registerTool: tool => { tools[tool.name] = tool; },
        appendEntry: (customType, data) => {
            if (!config.journalFailed) activeBranch.push({ type: "custom", customType, data });
        },
        sendMessage: (message, options) => {
            assert.deepEqual(options, { triggerTurn: false });
            if (!config.journalFailed) activeBranch.push({ type: "custom_message", ...message });
        },
    };
    createInboxExtension({
        sign,
        write: frame => {
            const match = /^\x1b\]7577;(.+):mac=([0-9a-f]{64})\x1b\\$/u.exec(frame);
            assert.ok(match);
            assert.equal(match[2], sign(match[1]));
            const fields = Object.fromEntries(match[1].split(":").map(field => {
                const equals = field.indexOf("=");
                return [field.slice(0, equals), field.slice(equals + 1)];
            }));
            const decode = value => Buffer.from(value, "base64").toString("utf8");
            reports.push({ state: fields.qstate, id: fields.qid, argv: fields.argv.split(",").map(decode),
                question: fields.question ? decode(fields.question) : undefined, cwd: decode(fields.cwd) });
        },
        hasTerminal: true,
        fileExists: () => !config.notSaved,
        newId: () => questionId,
        pid: 123,
        now: () => 1_800_000_000,
    })(pi);
    const fire = (name, event) => handlers[name](event, context);

    return {
        reports,
        notes,
        drafts,
        context,
        start: () => fire("session_start", {}),
        selectBranch: value => {
            activeBranch = value;
            fire("session_tree", {});
        },
        switchConversation: (id, value) => {
            activeId = id;
            activeBranch = value;
            fire("session_start", {});
        },
        ask: question => commands["ntilde-ask"](question, context),
        askFromTool: question => tools.ntilde_ask_user.execute("test", { question }, null, null, context),
        submit: (text, source = "interactive") => fire("input", { text, source }),
        answerCommand: text => commands["ntilde-answer"](text, context),
    };
}

test("a resumed conversation republishes its question, and an answer survives a second restart", async () => {
    const branch = [];
    const before = open(branch);
    before.start();
    await before.ask(sampleQuestion);
    assert.deepEqual(before.reports.map(report => report.state), ["clear", "pending"]);
    assert.deepEqual(before.reports.at(-1), {
        state: "pending", id: questionId, argv: ["pi", "--session", sessionId], question: sampleQuestion, cwd,
    });

    const resumed = open(structuredClone(branch));
    const resumedBranch = resumed.context.sessionManager.getBranch();
    resumed.start();
    assert.deepEqual(resumed.reports, [before.reports.at(-1)]);
    assert.equal(resumed.submit("yes", "rpc"), undefined);
    assert.equal(resumed.submit("/help"), undefined);
    assert.equal(resumed.reports.length, 1);
    assert.deepEqual(resumed.submit("Yes, continue."), { action: "handled" });
    assert.equal(resumedBranch.at(-1).content, `Answer to “${sampleQuestion}”: Yes, continue.`);
    assert.equal(resumed.reports.at(-1).state, "clear");

    const answered = open(structuredClone(resumedBranch));
    answered.start();
    assert.deepEqual(answered.reports.map(report => report.state), ["clear"]);
    assert.equal(answered.submit("Ordinary Pi prompt"), undefined);
});

test("the active branch owns the question, and switching conversations sends only their own state", async () => {
    const original = [];
    const first = open(original);
    await first.ask(sampleQuestion);
    first.selectBranch([]);
    assert.equal(first.reports.at(-1).state, "clear");
    first.selectBranch(original);
    assert.equal(first.reports.at(-1).state, "pending");
    first.switchConversation(secondSessionId, []);
    assert.equal(first.reports.at(-1).state, "clear");
    assert.deepEqual(first.reports.at(-1).argv, ["pi", "--session", secondSessionId]);
});

test("Pi can publish a question during a model turn and recover it without starting another turn", async () => {
    const branch = [];
    const inTurn = open(branch, { busy: true });
    const result = await inTurn.askFromTool(sampleQuestion);
    assert.match(result.content[0].text, /Inbox question saved/);
    assert.equal(branch[0].type, "custom");
    assert.equal(inTurn.reports.at(-1).state, "pending");
    await assert.rejects(() => inTurn.askFromTool("A second question?"), /Answer the pending/);

    const resumed = open(structuredClone(branch));
    resumed.start();
    assert.equal(resumed.reports.at(-1).question, sampleQuestion);
    assert.deepEqual(resumed.submit("Yes."), { action: "handled" });
    assert.equal(resumed.reports.at(-1).state, "clear");
});

test("unpersisted, invalid, busy, and failed journal updates send no question report", async () => {
    const newSession = open([], { notSaved: true });
    newSession.start();
    await newSession.ask(sampleQuestion);
    assert.equal(newSession.reports.length, 0);

    const normal = open();
    for (const text of ["", "line\nbreak", "a".repeat(501), "escape\x1btext"]) await normal.ask(text);
    assert.equal(normal.reports.length, 0);

    const rpc = open();
    rpc.context.mode = "rpc";
    rpc.start();
    await rpc.ask(sampleQuestion);
    assert.equal(rpc.reports.length, 0);

    const busy = open([], { busy: true });
    await busy.ask(sampleQuestion);
    assert.equal(busy.reports.length, 0);

    const errorState = {};
    const failed = open([], errorState);
    errorState.journalFailed = true;
    await failed.ask(sampleQuestion);
    assert.equal(failed.reports.length, 0);
    errorState.journalFailed = false;
    await failed.ask(sampleQuestion);
    await failed.ask("A second question?");
    errorState.journalFailed = true;
    failed.submit("yes");
    assert.deepEqual(failed.reports.map(report => report.state), ["pending"]);
    assert.deepEqual(failed.drafts, ["yes"]);
    assert.match(failed.notes.at(-1), /answer could not be saved/u);

    errorState.journalFailed = false;
    failed.submit(failed.drafts.at(-1));
    assert.equal(failed.reports.at(-1).state, "clear");
});

test("a slash-prefixed answer can be saved without running it as a slash command", async () => {
    const branch = [];
    const pi = open(branch);
    await pi.ask("Which directory should I use?");
    assert.equal(pi.submit("/help"), undefined);

    await pi.answerCommand("/home/node/project");
    assert.equal(branch.at(-1).content, "Answer to “Which directory should I use?”: /home/node/project");
    assert.equal(pi.reports.at(-1).state, "clear");
});
