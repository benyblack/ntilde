import { createHash } from "node:crypto";

// Pi consumes OSC7577_TOKEN before loading extensions. Capture the signer in
// the same process, without adding the token to another environment variable.
const token = process.env.OSC7577_TOKEN;
if (process.stdout.isTTY && token) {
    globalThis[Symbol.for("ntilde.pi.inbox.sign-resume")] = body =>
        createHash("sha256").update(body).update(":").update(token).digest("hex");
}
