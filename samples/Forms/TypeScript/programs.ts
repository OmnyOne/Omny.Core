import { FormService, MemoryFormStore } from "../../../src/omny-forms/server.ts";
import type { FormField } from "../../../src/omny-forms/index.ts";

// ../CSharp/Programs.cs is the same application in C#.

export type Session = { ageGroup: string; location: string; time: string };
export type Program = { id: string; name: string; sessions: Session[] };

const programs = new Map<string, Program>();
export const listPrograms = () => [...programs.values()];

/** What the application owns: who is registering, and the age group, location and time it offers. */
const registrationFields: FormField[] = [
    { id: "participant", type: "shortText", label: "Participant name", required: true, locked: true, pinned: true },
    {
        id: "ageGroup", type: "select", label: "Age group", required: true, locked: true, pinned: true,
        optionsFrom: { source: "program.ageGroups", dependsOn: [] }
    },
    {
        id: "location", type: "select", label: "Location", required: true, locked: true, pinned: true,
        help: "Choose an age group to see its locations.",
        optionsFrom: { source: "program.locations", dependsOn: ["ageGroup"] },
        enabledWhen: { field: "ageGroup", op: "answered" }
    },
    {
        id: "time", type: "select", label: "Time", required: true, locked: true, pinned: true,
        help: "Choose a location to see its times.",
        optionsFrom: { source: "program.times", dependsOn: ["ageGroup", "location"] },
        enabledWhen: { field: "location", op: "answered" }
    }
];

function options(formId: string, pick: (session: Session) => string, matches: (session: Session) => boolean = () => true) {
    const sessions = programs.get(formId)?.sessions.filter(matches) ?? [];
    return [...new Set(sessions.map(pick))].map(value => ({ value, label: value }));
}

export const forms = new FormService(new MemoryFormStore(), {
    "program.ageGroups": ({ formId }) => options(formId, session => session.ageGroup),
    "program.locations": ({ formId, answers }) =>
        options(formId, session => session.location, session => session.ageGroup === answers.ageGroup),
    "program.times": ({ formId, answers }) =>
        options(formId, session => session.time, session => session.ageGroup === answers.ageGroup && session.location === answers.location)
});

/** Creates a program and its registration form. */
export async function createProgram(tenantId: string, name: string, sessions: Session[]): Promise<Program> {
    const program = { id: crypto.randomUUID(), name, sessions };
    const created = await forms.create(tenantId, {
        id: program.id, title: `${name} registration`, fields: registrationFields,
        editorFieldTypes: ["shortText", "longText", "checkbox", "content"]
    });
    if (created.status !== "saved") throw new Error("The registration form could not be created");
    programs.set(program.id, program);
    return program;
}
