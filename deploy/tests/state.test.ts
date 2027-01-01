import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
// @ts-ignore The deployment runner is plain JavaScript.
import { remoteState } from "../state.mjs";

function fakeCloud() {
    const parameters = new Map<string, string>();
    const objects = new Map<string, string>();
    return { parameters, objects, client: {
        readParameter: async (name: string) => parameters.get(name),
        createParameter: async (name: string, value: string) => { if (!parameters.has(name)) parameters.set(name, value); },
        readObject: async (bucket: string, key: string) => objects.get(`${bucket}/${key}`),
        writeObject: async (bucket: string, key: string, body: string) => { objects.set(`${bucket}/${key}`, body); }
    } };
}

test("a second machine recovers the passphrase and configuration of a shared stack", async t => {
    const cloud = fakeCloud();
    const machine = () => {
        const directory = mkdtempSync(join(tmpdir(), "omny-state-"));
        t.after(() => rmSync(directory, { recursive: true }));
        const files = { passphraseFile: join(directory, "passphrase"), configFile: join(directory, "stack.yaml") };
        return { ...files, state: remoteState({ bucket: "state", application: "sample", stack: "sample-aws", ...files }, cloud.client) };
    };
    const first = machine();
    await first.state.restore();
    const passphrase = readFileSync(first.passphraseFile, "utf8");
    assert.ok(passphrase.length >= 40);
    assert.equal(statSync(first.passphraseFile).mode & 0o777, 0o600);
    writeFileSync(first.configFile, "config: first");
    await first.state.save();

    const second = machine();
    writeFileSync(second.passphraseFile, "a different local value");
    await second.state.restore();
    assert.equal(readFileSync(second.passphraseFile, "utf8"), passphrase, "the shared passphrase always wins");
    assert.equal(readFileSync(second.configFile, "utf8"), "config: first");
    assert.ok(![...cloud.objects.values()].some(value => value.includes(passphrase)), "the passphrase is not stored with the state");
    assert.equal(second.state.backend("us-east-1"), "s3://state/sample?region=us-east-1");
});
