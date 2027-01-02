import React, { useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { FormClient } from "../../../src/omny-forms/index.ts";
import { OmnyForm, OmnyFormEditor } from "../../../src/omny-forms/react.tsx";

const client = new FormClient();
const emptySession = { ageGroup: "", location: "", time: "" };

function App() {
    const [, id, view] = /^\/programs\/([^/]+)\/(form|register|registrations)$/.exec(location.pathname) ?? [];
    return <>
        <header><a href="/">Programs</a></header>
        <main>
            {view === "form" && <><h1>Registration form</h1><OmnyFormEditor client={client} formId={id} /></>}
            {view === "register" && <><h1>Register</h1><OmnyForm client={client} formId={id} submitLabel="Register" /></>}
            {view === "registrations" && <Registrations id={id} />}
            {!view && <Programs />}
        </main>
    </>;
}

function Programs() {
    const [programs, setPrograms] = useState([]);
    const [name, setName] = useState("");
    const [sessions, setSessions] = useState([emptySession]);
    const [error, setError] = useState("");

    useEffect(() => {
        fetch("/api/programs").then(response => response.json()).then(setPrograms).catch(() => setError("Could not load programs."));
    }, []);

    const change = (index, part) => setSessions(sessions.map((item, position) => position === index ? { ...item, ...part } : item));

    async function create(event) {
        event.preventDefault();
        const response = await fetch("/api/programs", {
            method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ name, sessions })
        });
        if (response.ok) location.href = `/programs/${(await response.json()).id}/form`;
        else setError(await response.text());
    }

    return <>
        <h1>Programs</h1>
        {programs.map(program => <article key={program.id}>
            <h2>{program.name}</h2>
            <p className="links">
                <a href={`/programs/${program.id}/register`}>Register</a>
                <a href={`/programs/${program.id}/form`}>Edit form</a>
                <a href={`/programs/${program.id}/registrations`}>Registrations</a>
            </p>
        </article>)}
        <form onSubmit={create}>
            <h2>New program</h2>
            <label>Program name <input type="text" value={name} onChange={event => setName(event.target.value)} /></label>
            <fieldset className="sessions">
                <legend>Sessions</legend>
                {sessions.map((session, index) => <div className="session" key={index}>
                    <label>Age group <input type="text" value={session.ageGroup} onChange={event => change(index, { ageGroup: event.target.value })} /></label>
                    <label>Location <input type="text" value={session.location} onChange={event => change(index, { location: event.target.value })} /></label>
                    <label>Time <input type="text" value={session.time} onChange={event => change(index, { time: event.target.value })} /></label>
                </div>)}
                <button type="button" onClick={() => setSessions([...sessions, emptySession])}>Add session</button>
            </fieldset>
            {error && <p role="alert">{error}</p>}
            <button type="submit">Create program</button>
        </form>
    </>;
}

function Registrations({ id }) {
    const [rows, setRows] = useState();
    const [error, setError] = useState("");

    useEffect(() => {
        load().catch(() => setError("Could not load registrations."));
        async function load() {
            const submissions = await client.submissions(id);
            // Each registration is shown with the version of the form that it answered.
            const versions = [...new Set(submissions.map(item => item.version))];
            const forms = new Map(await Promise.all(versions.map(async version => [version, await client.find(id, version)])));
            setRows(submissions.map(item => ({ ...item, fields: forms.get(item.version).fields.filter(field => field.type !== "content") })));
        }
    }, [id]);

    return <>
        <h1>Registrations</h1>
        {error && <p role="alert">{error}</p>}
        {rows?.length === 0 && <p>No registrations yet.</p>}
        {rows?.map(row => <article key={row.id}>
            <p className="omny-version">Form version {row.version}</p>
            <dl>{row.fields.map(field => <React.Fragment key={field.id}>
                <dt>{field.label}</dt><dd>{show(row.answers[field.id])}</dd>
            </React.Fragment>)}</dl>
        </article>)}
    </>;
}

const show = value => value === true ? "Yes" : value === false ? "No" : value ?? "—";

createRoot(document.getElementById("root")).render(<App />);
