import React, { useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { loadTenantUi, registerPwa } from "../Blazor/wwwroot/assets/tenant-ui.mjs";

function App() {
    const [visits, setVisits] = useState([]);
    const [name, setName] = useState("");
    const [error, setError] = useState("");
    const [busy, setBusy] = useState(false);
    const [session, setSession] = useState(null);

    async function load() {
        const response = await fetch("/api/visits");
        if (!response.ok) throw new Error("Could not load visits.");
        setVisits(await response.json());
    }

    useEffect(() => {
        load().catch(error => setError(error.message));
        fetch("/auth/session", { credentials: "same-origin" })
            .then(response => response.ok ? response.json() : null)
            .then(setSession)
            .catch(() => setSession(null));
    }, []);

    async function save(event) {
        event.preventDefault();
        setBusy(true);
        setError("");
        try {
            const response = await fetch("/api/visits", { method: "POST", body: name, headers: { "X-Omny-CSRF": "1" } });
            if (!response.ok) throw new Error("Could not save the visit.");
            setName("");
            await load();
        } catch (error) {
            setError(error.message);
        } finally {
            setBusy(false);
        }
    }

    return <main>
        <h1>Visit book</h1>
        <nav aria-label="Account">
            {session?.authenticated
                ? <><span>Signed in as {session.userId}</span>{" "}<a href="/auth/oidc/logout">Sign out</a></>
                : <a href="/auth/oidc/login?returnUrl=%2F">Sign in</a>}
        </nav>
        <form onSubmit={save}>
            <label htmlFor="name">Name</label>{" "}
            <input id="name" value={name} onChange={event => setName(event.target.value)} required maxLength={80} />{" "}
            <button disabled={busy}>Sign the visit book</button>
        </form>
        {error && <p role="alert">{error}</p>}
        <ul aria-label="Visits">{visits.map(visit => <li key={visit.id}>{visit.name}</li>)}</ul>
    </main>;
}

createRoot(document.getElementById("root")).render(<App />);
loadTenantUi(document.getElementById("tenant-feature")).catch(console.error);
registerPwa().catch(console.error);
