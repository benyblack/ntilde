import { randomUUID } from "node:crypto";
import { existsSync } from "node:fs";
import { isAbsolute } from "node:path";

const messageType = "ntilde-inbox-question";
const statusKey = "ntilde-inbox";
const maxQuestionLength = 500;
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u;
const invalidQuestionCharacter = /[\p{Cc}\p{Cs}\p{Zl}\p{Zp}]/u;

const encode = value => Buffer.from(value, "utf8").toString("base64");
const validQuestion = text => typeof text === "string" && text.trim().length > 0
    && text.length <= maxQuestionLength && !invalidQuestionCharacter.test(text);

function readPendingQuestion(session) {
    const branch = session.getBranch();
    for (let index = branch.length - 1; index >= 0; index--) {
        const entry = branch[index];
        if (entry.customType !== messageType || (entry.type !== "custom" && entry.type !== "custom_message")) continue;

        const details = entry.type === "custom" ? entry.data : entry.details;
        if (!details || !uuid.test(details.id)) continue;
        if (details.state === "answered") return null;
        if (details.state === "pending" && validQuestion(details.question)) return details;
    }

    return null;
}

function launchAllowsDemo() {
    // Like the demo's mux policy, support Pi's default directories and bare
    // session arguments. Other flags may impose restrictions that must resume too.
    const args = process.argv.slice(2);
    return !process.env.PI_CODING_AGENT_DIR &&
        (args.length === 0 || (args.length === 2 && args[0] === "--session" && uuid.test(args[1])));
}

export function createInboxExtension({
    sign = globalThis[Symbol.for("ntilde.pi.inbox.sign-resume")],
    write = data => process.stdout.write(data),
    hasTerminal = Boolean(process.stdout.isTTY) && launchAllowsDemo(),
    fileExists = existsSync,
    newId = randomUUID,
    pid = process.pid,
    now = () => Math.floor(Date.now() / 1000),
} = {}) {
    return pi => {
        function canReport(ctx) {
            return ctx.mode === "tui" && hasTerminal && typeof sign === "function";
        }

        function resumeCommand(ctx) {
            const session = ctx.sessionManager;
            const id = session.getSessionId();
            const file = session.getSessionFile();
            const cwd = session.getCwd();
            if (!uuid.test(id) || !file || !fileExists(file) || !isAbsolute(cwd)
                || invalidQuestionCharacter.test(cwd) || cwd !== ctx.cwd) return null;

            return `pid=${pid}:time=${now()}:argv=${["pi", "--session", id].map(encode).join(",")}:cwd=${encode(cwd)}`;
        }

        function report(ctx, pending) {
            const command = canReport(ctx) ? resumeCommand(ctx) : null;
            if (!command) return;

            const questionFields = pending
                ? `qstate=pending:qid=${pending.id}:question=${encode(pending.question)}`
                : "qstate=clear";
            const body = `${command}:${questionFields}`;
            write(`\x1b]7577;${body}:mac=${sign(body)}\x1b\\`);
            ctx.ui.setStatus(statusKey, pending ? "Inbox question pending · type your answer" : undefined);
        }

        function restore(ctx) {
            if (canReport(ctx)) report(ctx, readPendingQuestion(ctx.sessionManager));
        }

        pi.on("session_start", (_, ctx) => restore(ctx));
        pi.on("session_tree", (_, ctx) => restore(ctx));

        function publishQuestion(ctx, text, fromTool) {
            if (!canReport(ctx) || !resumeCommand(ctx)) {
                return "Open a saved Pi conversation in the ntilde Inbox demo first.";
            }

            const question = text.trim();
            if (!validQuestion(question)) return "Enter one line of up to 500 characters.";
            if (readPendingQuestion(ctx.sessionManager)) return "Answer the pending Inbox question first.";
            if (!fromTool && !ctx.isIdle()) return "Wait for Pi to finish before adding an Inbox question.";

            const details = { state: "pending", id: newId(), question };
            if (fromTool) {
                // This writes synchronously and stays out of the model's message sequence while a tool runs.
                pi.appendEntry(messageType, details);
            } else {
                pi.sendMessage({ customType: messageType, content: `Question: ${question}`, details, display: true },
                    { triggerTurn: false });
            }

            const saved = readPendingQuestion(ctx.sessionManager);
            if (saved?.id !== details.id) return "The question could not be saved in the Pi conversation.";
            report(ctx, saved);
        }

        pi.registerCommand("ntilde-ask", {
            description: "Save a question for the ntilde Agent Inbox",
            handler: async (args, ctx) => {
                const error = publishQuestion(ctx, args, false);
                if (error) ctx.ui.notify(error, "warning");
            },
        });

        function saveAnswer(ctx, pending, answer) {
            if (!ctx.isIdle()) return "Wait for Pi to finish before answering the Inbox question.";
            if (!resumeCommand(ctx)) return "The Pi conversation is unavailable. Try again when it can be saved.";

            const details = { state: "answered", id: pending.id };
            const failed = "The answer could not be saved in the Pi conversation. Try again.";
            try {
                pi.sendMessage({
                    customType: messageType,
                    content: `Answer to “${pending.question}”: ${answer}`,
                    details,
                    display: true,
                }, { triggerTurn: false });
            } catch {
                return failed;
            }

            if (readPendingQuestion(ctx.sessionManager)) return failed;
            report(ctx, null);
        }

        function keepDraft(ctx, text, error) {
            ctx.ui.setEditorText(text);
            ctx.ui.notify(error, "warning");
        }

        pi.registerCommand("ntilde-answer", {
            description: "Answer an Inbox question, including an answer that starts with /",
            handler: async (args, ctx) => {
                const pending = canReport(ctx) ? readPendingQuestion(ctx.sessionManager) : null;
                const answer = args.trim();
                if (!pending || !answer) {
                    ctx.ui.notify(pending ? "Enter an answer after /ntilde-answer." : "There is no pending Inbox question.", "warning");
                    return;
                }

                const error = saveAnswer(ctx, pending, answer);
                if (error) keepDraft(ctx, `/ntilde-answer ${args}`, error);
            },
        });

        if (hasTerminal && typeof sign === "function") {
            pi.registerTool({
                name: "ntilde_ask_user",
                label: "Ask in Agent Inbox",
                description: "Save one question for the user's ntilde Agent Inbox. End the current turn after "
                    + "a successful call so the user can answer in the Pi pane. The answer will be available "
                    + "as context for the next turn.",
                parameters: {
                    type: "object",
                    properties: { question: { type: "string", minLength: 1, maxLength: maxQuestionLength } },
                    required: ["question"],
                    additionalProperties: false,
                },
                execute: async (_, { question }, signal, _onUpdate, ctx) => {
                    signal?.throwIfAborted();
                    const error = publishQuestion(ctx, question, true);
                    if (error) throw new Error(error);
                    return { content: [{ type: "text", text: `Inbox question saved: ${question.trim()}` }] };
                },
            });
        }

        pi.on("input", (event, ctx) => {
            const answer = event.text.trim();
            if (!canReport(ctx) || event.source !== "interactive" || !answer || answer.startsWith("/")) return;
            const pending = readPendingQuestion(ctx.sessionManager);
            if (!pending) return;

            const error = event.images?.length
                ? "Enter a text answer to the Inbox question."
                : saveAnswer(ctx, pending, answer);
            if (error) keepDraft(ctx, event.text, error);
            return { action: "handled" };
        });
    };
}

export default function ntildeInbox(pi) {
    createInboxExtension()(pi);
}
