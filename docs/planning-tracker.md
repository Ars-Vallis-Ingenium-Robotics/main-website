# Planning tracker

The project planning module (`/admin/projects`) is being extended into a
small task tracker for the club. This file is the working spec. It records
what is in scope, what is not, and what each slice must prove.

## Why

Members asked for one shared, current timeline: who owns what, what is due,
and who needs help, without having to ask in Discord. The tracker lives in
this site because the accounts, teams and Discord bot are already here.

## Frozen scope for the 2026-27 season

1. Fix the blank-description rejection and show save and error messages.
2. Pick the assignee from the team's accounts.
3. Members update status and progress on their own tasks; a "My tasks" page.
4. A board per team with one-tap status moves that work without JavaScript.
5. A club-wide page: due soon, overdue, blocked or needs help with a reason.
6. Discord: a weekly digest per team; a post when a task is blocked or overdue.
7. Nightly off-host backup (done, see `docs/backups.md`), module tables in
   the numbered migrations, promotion to production.
8. The module's code rewritten readably, with a contributor note.

Later, not this season: cross-team dependencies, comments, a printable
schedule, a Discord command for "my tasks", tasks linked to purchasing.

Out of scope: sprints, custom workflows or fields, automation rules,
real-time editing, drag-and-drop Gantt, email, file uploads.

## Readability standard

This applies to every file the tracker touches, tests included.

- One statement per line. No line longer than 120 characters.
- Small named methods and components in place of dense one-liners.
- Names that say what a thing is: `project`, `task`, `connection`, not
  `p`, `t`, `c`.
- A short comment where the reason for the code is not obvious. No comment
  that only repeats the code.
- Tests named for the behaviour they prove.

A change that passes its tests but breaks this standard is not done.

## Slice 1: foundations (items 1, 8 and the migration part of 7)

Behaviour stays the same except where listed under "Changes".

### Changes

- A project or task can be saved with an empty description.
- After every save, archive or failed save, the page shows a message that
  says what happened. A failed save says why (for example: the due date is
  before the start date, or the dependency would create a loop).
- "Updated" times are shown as a readable Pacific date and time, not a raw
  timestamp.
- The module's tables are created by a numbered step in `SiteDb.Migrations`
  and the separate start-up initializer is removed.
- The page asks the database for each project's tasks and dependencies
  once, not once per task.
- Dates are shown as "Jan 10, 2026".
- The archive form checks its anti-forgery token. Before, another website
  could have archived a project on a signed-in lead's behalf.
- An archived project cannot be renamed, given tasks or archived again.
  Before, a lead who still had its address could change it unseen.
- The "Create project" form is shown only to someone who leads a team, and
  lists only the teams they lead. Before, a member could fill it in and
  get "not found".
- A finished task is never overdue. "Today" is the Pacific date, so a task
  becomes overdue at Pacific midnight.
- The task filter stays on the chosen value after "Filter" is pressed.
- A timeline bar is green when its task is done and red when it is blocked.
- On each project card the timeline and task list come first. The lead's
  forms ("Add milestone", "Rename or archive project") are folded away
  below them, so on a phone the timeline is near the top.
- The "depends on" choices are one labelled group on their own row.
- Fields, checkboxes and fold-out headings are at least 44 pixels tall.

Known and left for a later slice: after a refused save the form comes back
empty, so what was typed has to be entered again.

### Acceptance checks

- The four scenarios in the old `tests/e2e/projects.mjs` pass against the
  rewritten module with the test file unchanged.
- The rewritten `tests/e2e/projects.mjs` passes. It covers each change
  above except the bar colours, and each reason a save is refused.
- A database that already has the module's tables from the old initializer
  starts cleanly with the new migration and keeps its projects.
- `tests/e2e/csp-lint.mjs` still passes.
- `scripts/check-line-length.mjs` passes: no file in the module has a line
  over 120 characters.
- `CONTRIBUTING.md` states the readability standard.

## Later slices

Each gets its own acceptance checks here before work starts.

- Slice 2: items 2 and 3 (assignee from accounts, members update their own
  tasks, "My tasks").
- Slice 3: items 4 and 5 (team board, club-wide due and blocked page).
- Slice 4: item 6 (Discord digest and alerts).
