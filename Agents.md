# Agent instructions

Omny.Core is a reusable application framework. Keep all changes generic and useful to multiple consumers.

- Name code, tests, migrations, samples, branches, commits, and docs for the framework capability or integration contract—not for a downstream product that motivated the work.
- Do not add a consumer's product name, domain vocabulary, routes, schemas, fixtures, or acceptance criteria to Core. Keep product-specific behavior and data in the consuming repository.
- Use neutral sample fixtures to prove framework behavior. A sample can exercise an integration contract, but should not become a shadow implementation of a consumer application.
- Prefer the smallest portable contract and a matching Core-owned regression test. Keep consumer tests focused on consumer behavior; do not move product rules into Core to make a framework abstraction appear generic.
- Before committing, inspect the full diff and search new/changed files for consumer-specific names or concepts. Branch and commit messages must describe the generic capability.
- Run the affected Core checks and record exact commands and results in the handoff. Do not claim unavailable checks passed.
- Do not publish, deploy, or change shared external resources unless the user explicitly authorizes that action.
