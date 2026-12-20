# Contributing

This applies to everyone who changes this repository, people and AI agents alike.

## Write code that can be read

Someone who did not write the code must be able to open a file, follow it, and find a fault.
A change that passes its tests but is hard to read is not finished.

- **One statement per line.** No line longer than 120 characters.
- **Small named pieces.** A method, component or function does one job and has a name that says
  what the job is. Break up a long one-liner instead of adding to it.
- **Names say what a thing is.** `project`, `task`, `connection`; not `p`, `t`, `c`.
- **Comment the reason, not the code.** Write a short comment where a reader would ask "why?".
  Do not write a comment that only repeats the line below it.
- **Public types and methods say what they are for** in a doc comment.
- **Long SQL goes in a multi-line string**, one clause per line.
- **Razor pages hold markup.** Put logic in `@code` or in a small class beside the component, and
  give each element its own line.
- **Tests are named for the behaviour they prove**, and read top to bottom like the steps a person
  would take.

The planning module is the worked example: `src/AviSite.Web/Store/ProjectPlans.cs`,
`src/AviSite.Web/Components/Projects/` and `tests/e2e/projects.mjs`.

### Which code this covers

All new code, and any file you change substantially. Older files written before this rule still
have very long lines. Bring a file up to the standard when you next work in it, and then add it to
the list in `scripts/check-line-length.mjs` so it stays that way.

### The check

```bash
node scripts/check-line-length.mjs
```

It fails when a listed file has a line over 120 characters. CI runs it on every push. It only
measures line length, so it cannot tell whether code is clear; a reviewer still has to read it.

## Before you open a pull request

```bash
dotnet build src/AviSite.Web -c Release      # no errors, no new warnings
node tests/e2e/csp-lint.mjs                  # no inline scripts or handlers
node scripts/check-line-length.mjs
node tests/e2e/projects.mjs                  # or the test for the module you changed
```

Each module's end-to-end test builds its own copy of the site and runs it on a fresh database, so
it needs nothing running. See the README for the browser smoke test.

## Other rules that already apply

- Design and accessibility: [`DESIGN.md`](DESIGN.md).
- Pages are static server-rendered: behaviour is plain forms that work without JavaScript, and the
  content security policy forbids inline scripts and handlers.
- Database changes are a new numbered step at the end of `SiteDb.Migrations`. Never edit an
  earlier step.
- This repository is public. Keep passwords, tokens, account names and server-only settings out
  of it.
