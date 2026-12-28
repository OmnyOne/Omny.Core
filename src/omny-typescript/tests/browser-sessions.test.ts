import { strict as assert } from "node:assert";
import { test } from "node:test";
import { allowsSessionMutation } from "../browser-sessions.ts";

test("session mutations require same origin, same site, and the CSRF header", () => {
    const valid = new Request("https://club.test/auth/session", {
        method: "POST",
        headers: {
            Origin: "https://club.test",
            "Sec-Fetch-Site": "same-origin",
            "X-Omny-CSRF": "1"
        }
    });
    assert.equal(allowsSessionMutation(valid, "https://club.test"), true);

    for (const headers of [
        { Origin: "https://club.test", "X-Omny-CSRF": "1" },
        { Origin: "https://club.test", "Sec-Fetch-Site": "same-site", "X-Omny-CSRF": "1" },
        { Origin: "https://outside.test", "Sec-Fetch-Site": "same-origin", "X-Omny-CSRF": "1" },
        { Origin: "https://club.test", "Sec-Fetch-Site": "same-origin" }
    ]) {
        const request = new Request("https://club.test/auth/session", { method: "POST", headers });
        assert.equal(allowsSessionMutation(request, "https://club.test"), false);
    }
});
