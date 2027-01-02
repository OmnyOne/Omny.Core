# Forms

Forms is a Core feature with a backend and a visual part. An application creates a form and decides which fields are fixed. A site manager adds fields to it. Every save is a new version, and both the browser and the server validate answers.

## Packages

Take only the parts you need. Any backend works with any frontend.

| Part | C# | TypeScript |
| ---- | -- | ---------- |
| Contract, rules, client and UI state | `Omny.Core.Forms` | `@omny/forms` |
| Backend service | `FormService` in `Omny.Core.Forms` | `@omny/forms/server` |
| HTTP routes | `Omny.Core.Forms.Web` | `createFormsHandler` in `@omny/forms/server` |
| Components | `Omny.Core.Forms.Blazor` | `@omny/forms/react` (React is an optional peer dependency) |

The components are `OmnyForm` and `OmnyFormEditor`. Both languages render the same elements and class names and ship no styles, so one stylesheet covers both. To build your own UI, use `FormSession` and `FormEditorSession`, which hold all of the state.

## Create a form

The application registers where its options come from, then creates the form:

```ts
const forms = new FormService(store, {
    "program.locations": ({ formId, answers }) => locationsFor(formId, answers.ageGroup)
});
await forms.create(tenantId, {
    id: program.id,
    title: "Registration",
    editorFieldTypes: ["shortText", "longText", "checkbox", "content"],
    fields: [
        { id: "ageGroup", type: "select", label: "Age group", required: true, locked: true, pinned: true, options },
        {
            id: "location", type: "select", label: "Location", required: true, locked: true, pinned: true,
            optionsFrom: { source: "program.locations", dependsOn: ["ageGroup"] },
            enabledWhen: { field: "ageGroup", op: "answered" }
        }
    ]
});
```

`FormService.CreateAsync` is the C# equivalent. See [programs.ts](../samples/Forms/TypeScript/programs.ts) and [Programs.cs](../samples/Forms/CSharp/Programs.cs) for the same application in each language.

## Fields

| Type | Answer |
| ---- | ------ |
| `shortText`, `longText` | Text. Limits default to 200 and 4,000 characters; set `minLength` and `maxLength` to change them. |
| `checkbox` | True or false. `required` means that it must be checked. |
| `select` | One value from `options`, or from `optionsFrom` when the application supplies them at run time. |
| `content` | None. Shows read-only `text`. |

- `locked`: an editor cannot change or remove the field.
- `pinned`: an editor cannot move or remove the field, or put anything before it.
- `editorFieldTypes`: the types that an editor can add.

The server compares each edit with the stored form, so a browser cannot remove a lock. The application can change its own locked fields with `publish` (`PublishAsync`).

## Conditions

`enabledWhen` keeps a field disabled until its condition is true. A condition is `{ field, op, value }`, where `op` is `answered`, `equals` or `notEquals`, or a group: `{ all: [...] }` or `{ any: [...] }`. It can only use fields above it. A field with `optionsFrom` also stays disabled until it has options.

When an answer changes, answers that depended on it are cleared. The server rejects an answer to a disabled field and looks up `optionsFrom` again on submission, so an option that is no longer available is refused.

Enabling a field is the only effect in this version. Conditions do not hide fields or control pages.

## Versions

A save names the version it started from. If someone else saved first, it gets status 409 and nothing is overwritten. Submissions must answer the current version; an open form that gets 409 loads the new version and keeps the answers that still apply. Each submission records its version, so you can show it with the questions that were asked.

## Routes

| Route | Access |
| ----- | ------ |
| `GET /api/forms/{id}` | Public |
| `POST /api/forms/{id}/options/{fieldId}` | Public |
| `POST /api/forms/{id}/submissions` | Public |
| `POST /api/forms/{id}/versions` | `forms.edit` |
| `GET /api/forms/{id}/versions`, `GET /api/forms/{id}/versions/{version}` | `forms.review` |
| `GET /api/forms/{id}/submissions` | `forms.review` |

Responses use 400 for malformed JSON, 409 for a stale version and 422 for a list of `{ fieldId, code, message }` errors. Both hosts must be given an authorization callback. In C#, `FormEndpoints.TenantPermissions` uses the tenant's roles. A TypeScript host with cookie sessions must apply `allowsSessionMutation` from `@omny/core` before the handler; the clients already send `X-Omny-CSRF`.

## Storage

Implement `IFormStore` or `FormStore`. Version inserts must be atomic, for example with a unique key on tenant, form and version. `addSubmission` is where an application can write its own record and outbox event in the same transaction. Core includes only an in-memory store, which loses everything on restart. Answers can hold personal information, so choose storage and retention to match.

## Keep the languages in sync

[`tests/forms/conformance.json`](../tests/forms/conformance.json) lists inputs with the exact results, including messages. Both test suites run it. When you change a rule, change the cases first, then `rules.ts` and `FormRules.cs`. The browser suite also sends the same requests to both backends and compares the JSON.

## Run the sample

A manager creates a program with sessions (age group, location and time), which creates its registration form. The manager then adds fields, and participants register. The sample has no sign-in: everyone is a manager.

```sh
npm ci --prefix samples/Forms/React
npm run build --prefix samples/Forms/React
node samples/Forms/TypeScript/server.ts
```

Open `http://127.0.0.1:5180`. To use the Blazor frontend with the TypeScript backend:

```sh
dotnet publish samples/Forms/Blazor -c Release
OMNY_SITE=samples/Forms/Blazor/bin/Release/net10.0/publish/wwwroot node samples/Forms/TypeScript/server.ts
```

For the C# backend, replace the `node` command with `dotnet run --project samples/Forms/CSharp`, and use an absolute path for `OMNY_SITE`.

## Test

```sh
dotnet run --project tests/Omny.Core.Forms.Tests
npm ci --prefix src/omny-forms
npm test --prefix src/omny-forms
```

After building both frontends as above, run every backend and frontend pair in a browser:

```sh
dotnet build samples/Forms/CSharp -c Release
npm ci --prefix tests/e2e
npx --prefix tests/e2e playwright install chromium
npm run test:forms --prefix tests/e2e
```

Set `OMNY_FORMS_TARGETS=typescript-blazor` to run one pair.
