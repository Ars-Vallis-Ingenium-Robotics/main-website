// End-to-end checks for the project planning page (/admin/projects).
//
// The test copies the site into a throwaway folder, builds it, and runs it on a fresh database.
// It then drives the page the way a browser would: it reads the forms, posts them, follows the
// redirect, and reads what the page says.
//
// Run from the repository root:  node tests/e2e/projects.mjs
import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { fileURLToPath } from "node:url";

// ---------- Where things are ----------

const testFolder = path.dirname(fileURLToPath(import.meta.url));
const repositoryRoot = path.resolve(testFolder, "../..");
const siteSource = path.join(repositoryRoot, "src/AviSite.Web");
const buildScratch = path.join(siteSource, "obj");

fs.mkdirSync(buildScratch, { recursive: true });
const fixtureRoot = fs.mkdtempSync(path.join(buildScratch, "projects-e2e-"));
const fixtureSite = path.join(fixtureRoot, "src/AviSite.Web");
const freshData = path.join(fixtureRoot, "data");
const upgradedData = path.join(fixtureRoot, "data-from-earlier-release");

// ---------- Made-up club ----------

const groups = [
  { id: "avi", name: "AVI Robotics" },
  { id: "sms", name: "Sequoia Marine Solutions", parent: "avi" },
  { id: "sms-sibling", name: "SMS Sibling", parent: "avi" },
  { id: "partner", name: "Partner Robotics" },
];

// Each person: sign-in name, the team they belong to, and their role in that team.
const people = [
  ["owner", "avi", "Lead"],
  ["team-manager", "sms", "Lead"],
  ["sibling-manager", "sms-sibling", "Lead"],
  ["member", "sms", "Member"],
  ["other-tenant", "partner", "Lead"],
];

const accounts = people.map(([name, group, role]) => ({
  name,
  email: `${name}@example.test`,
  stamp: name,
  role: "Member",
  teams: [{ group, role }],
}));

// ---------- What the page should say ----------

const savedProjectMessage = "Project saved.";
const savedTaskMessage = "Milestone saved.";
const archivedMessage = "Project archived.";
const genericProblemMessage = "Not saved. Check the form and try again.";

const notInAnyProject = "0".repeat(32);

// One row per reason a task is refused: what the form sends, the code in the redirect, and the sentence shown.
const refusedTasks = [
  {
    reason: "no title",
    fields: { title: "   " },
    code: "title-missing",
    message: "Not saved: a title is required.",
  },
  {
    reason: "a title over 120 characters",
    fields: { title: "T".repeat(121) },
    code: "title-long",
    message: "Not saved: the title is longer than 120 characters.",
  },
  {
    reason: "a description over 2,000 characters",
    fields: { description: "D".repeat(2001) },
    code: "description-long",
    message: "Not saved: the description is longer than 2,000 characters.",
  },
  {
    reason: "an owner that is not an email address",
    fields: { ownerEmail: "not-an-email" },
    code: "owner",
    message: "Not saved: the owner needs a valid email address.",
  },
  {
    reason: "a date that does not exist",
    fields: { startDate: "2026-02-30" },
    code: "dates",
    message: "Not saved: enter a start date and a due date.",
  },
  {
    reason: "a due date before the start date",
    fields: { startDate: "2026-02-10", dueDate: "2026-02-09" },
    code: "due-before-start",
    message: "Not saved: the due date is before the start date.",
  },
  {
    reason: "progress above 100",
    fields: { progress: "101" },
    code: "progress",
    message: "Not saved: progress must be a whole number from 0 to 100.",
  },
  {
    reason: "progress that is not a number",
    fields: { progress: "half" },
    code: "progress",
    message: "Not saved: progress must be a whole number from 0 to 100.",
  },
  {
    reason: "a status that is not one of the choices",
    fields: { status: "Finished" },
    code: "status",
    message: "Not saved: that status is not one of the choices.",
  },
  {
    reason: "a dependency from outside the project",
    fields: { dependency: notInAnyProject },
    code: "dependency",
    message: "Not saved: a milestone can only depend on milestones in the same project.",
  },
  {
    reason: "an edit of a task that is not in the project",
    fields: { taskId: notInAnyProject },
    code: "task",
    message: "Not saved: that milestone is not part of this project.",
  },
];

// The tables exactly as the release before numbered migration 13 created them at start-up.
const tablesFromEarlierRelease = `
  CREATE TABLE project_plans (
    id TEXT PRIMARY KEY,
    team_id TEXT NOT NULL,
    title TEXT NOT NULL,
    description TEXT NOT NULL,
    archived INTEGER NOT NULL DEFAULT 0,
    actor TEXT NOT NULL,
    updated_utc TEXT NOT NULL
  );
  CREATE INDEX project_plans_team ON project_plans(team_id, archived);
  CREATE TABLE project_tasks (
    id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL REFERENCES project_plans(id) ON DELETE CASCADE,
    title TEXT NOT NULL,
    owner_email TEXT NOT NULL,
    status TEXT NOT NULL,
    start_date TEXT NOT NULL,
    due_date TEXT NOT NULL,
    progress INTEGER NOT NULL CHECK(progress BETWEEN 0 AND 100),
    description TEXT NOT NULL,
    actor TEXT NOT NULL,
    updated_utc TEXT NOT NULL
  );
  CREATE INDEX project_tasks_project ON project_tasks(project_id, start_date);
  CREATE TABLE project_dependencies (
    task_id TEXT NOT NULL REFERENCES project_tasks(id) ON DELETE CASCADE,
    depends_on TEXT NOT NULL REFERENCES project_tasks(id) ON DELETE CASCADE,
    PRIMARY KEY(task_id, depends_on),
    CHECK(task_id <> depends_on)
  );
  CREATE TABLE project_events (
    id INTEGER PRIMARY KEY,
    project_id TEXT NOT NULL,
    task_id TEXT,
    action TEXT NOT NULL,
    actor TEXT NOT NULL,
    at_utc TEXT NOT NULL
  );
  CREATE INDEX project_events_project ON project_events(project_id, id);
`;

// ---------- Building and running the site ----------

let site = null;
let siteAddress = "";
let siteLog = "";
let passedCount = 0;

function reportPassed(behaviour) {
  passedCount += 1;
  console.log(`ok ${passedCount} - ${behaviour}`);
}

function pause(milliseconds) {
  return new Promise(resolve => setTimeout(resolve, milliseconds));
}

function isSecretFile(filePath) {
  return path.basename(filePath).startsWith(".env");
}

/** Copies the site into the throwaway folder and builds it there, so the test never touches a real build. */
function buildFixture() {
  const leftOut = new Set(["bin", "obj", "App_Data"]);
  fs.mkdirSync(fixtureSite, { recursive: true });

  for (const name of fs.readdirSync(siteSource)) {
    if (leftOut.has(name) || isSecretFile(name)) {
      continue;
    }
    const from = path.join(siteSource, name);
    const to = path.join(fixtureSite, name);
    fs.cpSync(from, to, { recursive: true, filter: copied => !isSecretFile(copied) });
  }
  fs.cpSync(path.join(repositoryRoot, "content"), path.join(fixtureRoot, "content"), { recursive: true });

  const build = spawnSync("dotnet", ["build", "-c", "Release", "--nologo"], { cwd: fixtureSite, stdio: "inherit" });
  if (build.error) {
    throw build.error;
  }
  assert.equal(build.status, 0, "the fixture builds");
}

function writeAccounts(dataDirectory) {
  fs.mkdirSync(dataDirectory, { recursive: true });
  const accountsFile = path.join(dataDirectory, "accounts.json");
  fs.writeFileSync(accountsFile, JSON.stringify({ groups, accounts }));
}

/** Asks the operating system for a port nobody is using. */
async function findFreeAddress() {
  const probe = net.createServer();
  await new Promise((resolve, reject) => {
    probe.once("error", reject);
    probe.listen(0, "127.0.0.1", resolve);
  });
  const address = `http://127.0.0.1:${probe.address().port}`;
  await new Promise(resolve => probe.close(resolve));
  return address;
}

async function siteIsHealthy() {
  try {
    const response = await fetch(siteAddress + "/healthz", { signal: AbortSignal.timeout(1000) });
    return response.ok;
  } catch {
    return false;
  }
}

function keepLog(chunk) {
  // Only the end of the log is kept; it is printed when a check fails.
  siteLog = (siteLog + chunk).slice(-20000);
}

async function startSite(dataDirectory) {
  siteAddress = await findFreeAddress();

  // Only these are passed on, so nothing from the real environment leaks into the test site.
  const environment = {
    PATH: process.env.PATH,
    HOME: process.env.HOME,
    DOTNET_ENVIRONMENT: "Development",
    Store__DataDirectory: dataDirectory,
    PayPal__Mode: "Off",
    SmsSite__AviBaseUrl: siteAddress,
  };
  for (const name of ["TMPDIR", "DOTNET_ROOT"]) {
    if (process.env[name]) {
      environment[name] = process.env[name];
    }
  }

  site = spawn("dotnet", ["bin/Release/net10.0/AviSite.Web.dll", "--urls", siteAddress], {
    cwd: fixtureSite,
    env: environment,
    stdio: ["ignore", "pipe", "pipe"],
  });
  site.stdout.on("data", keepLog);
  site.stderr.on("data", keepLog);

  for (let attempt = 0; attempt < 300 && site.exitCode === null; attempt += 1) {
    if (await siteIsHealthy()) {
      return;
    }
    await pause(100);
  }
  throw new Error("the site did not start");
}

async function stopSite() {
  if (!site || site.exitCode !== null) {
    return;
  }
  const exited = new Promise(resolve => site.once("exit", resolve));
  site.kill("SIGTERM");
  const forceStop = setTimeout(() => site.kill("SIGKILL"), 4000);
  await exited;
  clearTimeout(forceStop);
}

// ---------- Talking to the site like a browser ----------

/** A visitor with their own cookies. Redirects are not followed, so a check can read where one points. */
function newVisitor() {
  const cookies = new Map();

  function rememberCookies(response) {
    for (const header of response.headers.getSetCookie()) {
      const pair = header.split(";", 1)[0];
      const equalsAt = pair.indexOf("=");
      cookies.set(pair.slice(0, equalsAt), pair.slice(equalsAt + 1));
    }
  }

  async function request(url, options = {}) {
    const cookieHeader = [...cookies].map(([name, value]) => `${name}=${value}`).join("; ");
    const response = await fetch(siteAddress + url, {
      ...options,
      redirect: "manual",
      signal: AbortSignal.timeout(10000),
      headers: { ...options.headers, cookie: cookieHeader },
    });
    rememberCookies(response);
    return response;
  }

  return {
    cookies,
    get: url => request(url),
    post: (url, fields) => request(url, { method: "POST", body: toFormBody(fields) }),
  };
}

/** Form fields as a browser sends them. A list value is sent once per item, like ticked checkboxes. */
function toFormBody(fields) {
  const body = new URLSearchParams();
  for (const [name, value] of Object.entries(fields)) {
    const values = Array.isArray(value) ? value : [value];
    for (const item of values) {
      body.append(name, item);
    }
  }
  return body;
}

/** Waits for a response, checks its status, and returns its text and where it redirects to. */
async function expectStatus(responsePromise, status) {
  const response = await responsePromise;
  const text = await response.text();
  assert.equal(response.status, status, `${response.url} answered ${response.status}: ${text.slice(0, 500)}`);
  return { text, location: response.headers.get("location") };
}

async function readPage(visitor, url = "/admin/projects") {
  const page = await expectStatus(visitor.get(url), 200);
  return page.text;
}

function allForms(html) {
  return [...html.matchAll(/<form\b[^>]*>[\s\S]*?<\/form>/g)].map(match => match[0]);
}

/** The first form on the page that posts to the given address. */
function findForm(html, action) {
  const form = allForms(html).find(candidate => candidate.includes(`action="${action}"`));
  assert.ok(form, `the page has a form for ${action}`);
  return form;
}

function fieldValue(html, name) {
  const nameThenValue = new RegExp(`<input[^>]*name="${name}"[^>]*value="([^"]*)"`);
  const valueThenName = new RegExp(`<input[^>]*value="([^"]*)"[^>]*name="${name}"`);
  const match = html.match(nameThenValue) || html.match(valueThenName);
  assert.ok(match, `the form has a field named ${name}`);
  return match[1];
}

/** The hidden anti-forgery field every form carries; a post without it is refused. */
function antiForgeryField(formHtml) {
  return { __RequestVerificationToken: fieldValue(formHtml, "__RequestVerificationToken") };
}

async function signIn(name) {
  const visitor = newVisitor();
  const loginPage = await expectStatus(visitor.get("/admin/login"), 200);
  const loginForm = findForm(loginPage.text, "/admin/dev-login");
  const fields = { email: `${name}@example.test`, ...antiForgeryField(loginForm) };
  await expectStatus(visitor.post("/admin/dev-login", fields), 302);
  assert.ok(visitor.cookies.has("avi_admin"), `${name} is signed in`);
  return visitor;
}

// ---------- Reading the projects page ----------

/** The id of the task whose edit form shows the given title. */
function taskIdByTitle(html, title) {
  const editForm = allForms(html).find(form => {
    return form.includes('name="taskId"') && form.includes(`name="title" value="${title}"`);
  });
  assert.ok(editForm, `the page has an edit form for ${title}`);
  return fieldValue(editForm, "taskId");
}

function taskCount(html) {
  return [...html.matchAll(/name="taskId"/g)].length;
}

/** True when the schedule table has a row for the task. Only tasks that pass the filter get a row. */
function scheduleShows(html, title) {
  return html.includes(`<th scope="row">${title}</th>`);
}

/** The text of every success or problem message on the page. */
function shownMessages(html) {
  const messages = html.matchAll(/role="(?:status|alert)">([^<]*)<\/p>/g);
  return [...messages].map(match => match[1]);
}

function assertSuccessMessage(html, message) {
  assert.ok(html.includes(`role="status">${message}</p>`), `the page says "${message}"`);
}

function assertProblemMessage(html, message) {
  assert.ok(html.includes(`role="alert">${message}</p>`), `the page says "${message}"`);
}

/** A date some days from now, in the form a date field sends. */
function dateFromToday(days) {
  const date = new Date(Date.now() + days * 24 * 60 * 60 * 1000);
  return date.toISOString().slice(0, 10);
}

// ---------- Filling in the forms ----------

function projectFields(html, fields) {
  const form = findForm(html, "/admin/projects/save");
  return { ...antiForgeryField(form), teamId: "sms", description: "Plan detail", ...fields };
}

function taskFields(html, taskAddress, fields) {
  const form = findForm(html, taskAddress);
  return {
    ...antiForgeryField(form),
    title: "Milestone",
    ownerEmail: "member@example.test",
    status: "In progress",
    startDate: "2026-01-01",
    dueDate: "2026-01-10",
    progress: "35",
    description: "Task detail",
    ...fields,
  };
}

/** Posts a task and returns the address the site redirects to. */
async function postTask(visitor, html, taskAddress, fields) {
  const response = await expectStatus(visitor.post(taskAddress, taskFields(html, taskAddress, fields)), 302);
  return response.location;
}

// ---------- The checks ----------

async function anonymousVisitorsAreRefused() {
  const anonymous = newVisitor();
  await expectStatus(anonymous.get("/admin/projects"), 404);

  const fields = { teamId: "sms", title: "No", description: "", __RequestVerificationToken: "invalid" };
  await expectStatus(anonymous.post("/admin/projects/save", fields), 400);
}

/** Returns the new project's id. */
async function leadCreatesAndRenamesAProject(lead) {
  let html = await readPage(lead);
  assert.match(html, /No active projects/);

  const created = await expectStatus(
    lead.post("/admin/projects/save", projectFields(html, { title: "Delivery Plan" })),
    302);
  assert.match(created.location, /result=saved/);
  const projectId = new URL(created.location, siteAddress).searchParams.get("id");
  assert.match(projectId, /^[a-f0-9]{32}$/);

  html = await readPage(lead, created.location);
  assert.match(html, /Delivery Plan/);
  assertSuccessMessage(html, savedProjectMessage);

  const rename = { id: projectId, title: "Delivery Plan Revised", description: "Updated" };
  await expectStatus(lead.post("/admin/projects/save", projectFields(html, rename)), 302);
  html = await readPage(lead);
  assert.match(html, /Delivery Plan Revised/);
  return projectId;
}

/** Returns the ids of the two tasks it adds: Design, and Build which depends on Design. */
async function leadAddsTasksAndADependency(lead, taskAddress) {
  let html = await readPage(lead);
  const design = { title: "Design", startDate: "2026-01-01", dueDate: "2026-01-10", progress: "20" };
  const savedAt = await postTask(lead, html, taskAddress, design);
  assert.match(savedAt, /result=task-saved/);

  html = await readPage(lead, savedAt);
  assertSuccessMessage(html, savedTaskMessage);
  const designId = taskIdByTitle(html, "Design");

  const build = {
    title: "Build",
    startDate: "2026-01-05",
    dueDate: "2026-01-20",
    progress: "65",
    dependency: designId,
  };
  await postTask(lead, html, taskAddress, build);

  html = await readPage(lead);
  assert.match(html, /Depends on: Design/);
  const buildId = taskIdByTitle(html, "Build");
  return { designId, buildId };
}

async function timelinePlacesBarsByDate(lead) {
  const html = await readPage(lead);
  assert.match(html, /aria-label="Gantt timeline for Delivery Plan Revised"/);

  // The timeline runs Jan 1 to Jan 20: 20 days. Design covers the first 10, so its bar is the first half.
  const designBar = 'style="--bar-start: 0%; --bar-length: 50%" class="gantt-bar gantt-bar--in-progress">20%</span>';
  assert.ok(html.includes(designBar), "the Design bar starts at 0% and is 50% long");

  // Build starts on day 5 of 20 (20% along) and runs to the last day.
  const buildBar = 'style="--bar-start: 20%; --bar-length: 80%" class="gantt-bar gantt-bar--in-progress">65%</span>';
  assert.ok(html.includes(buildBar), "the Build bar starts at 20% and is 80% long");

  assert.match(html, /Jan 1, 2026 to Jan 10, 2026 · In progress · 20%/);
}

async function timesAreReadable(lead) {
  const html = await readPage(lead);
  const readableTime = String.raw`<time datetime="[^"]+">[A-Z][a-z]{2} \d{1,2}, \d{4}, \d{1,2}:\d{2} [AP]M</time>`;
  assert.match(html, new RegExp(String.raw`Updated\s+${readableTime}`), "the project shows a readable update time");

  assert.match(html, /Recent project history/);
  const historyLine = new RegExp(String.raw`TaskSaved · team-manager@example\.test ·\s+${readableTime}`);
  assert.match(html, historyLine, "the history shows readable times");
  assert.match(html, /Created · team-manager@example\.test/);
}

async function refusedProjectSaysWhy(lead) {
  const html = await readPage(lead);

  const noTitle = await expectStatus(lead.post("/admin/projects/save", projectFields(html, { title: " " })), 302);
  assert.match(noTitle.location, /problem=title-missing/);
  assertProblemMessage(await readPage(lead, noTitle.location), "Not saved: a title is required.");

  const longDescription = { title: "Too much detail", description: "D".repeat(2001) };
  const tooLong = await expectStatus(lead.post("/admin/projects/save", projectFields(html, longDescription)), 302);
  assert.match(tooLong.location, /problem=description-long/);
  assert.doesNotMatch(await readPage(lead), /Too much detail/);
}

async function refusedTaskSaysWhyAndStoresNothing(lead, taskAddress) {
  for (const refused of refusedTasks) {
    const before = await readPage(lead);
    const location = await postTask(lead, before, taskAddress, { title: "Refused", ...refused.fields });
    assert.ok(location.includes(`problem=${refused.code}`), `${refused.reason} redirects with ${refused.code}`);

    const after = await readPage(lead, location);
    assertProblemMessage(after, refused.message);
    assert.equal(taskCount(after), taskCount(before), `${refused.reason} adds no task`);
    assert.doesNotMatch(after, /<strong>Refused<\/strong>/);
  }
}

async function dependencyLoopsAreRefused(lead, taskAddress, taskIds) {
  const html = await readPage(lead);
  const loopMessage = "Not saved: that would make milestones depend on each other in a loop.";

  const onItself = { taskId: taskIds.designId, title: "Self", dependency: taskIds.designId };
  const selfLocation = await postTask(lead, html, taskAddress, onItself);
  assert.match(selfLocation, /problem=loop/);
  assertProblemMessage(await readPage(lead, selfLocation), loopMessage);

  // Build already depends on Design, so Design depending on Build would close a loop.
  const closingTheLoop = { taskId: taskIds.designId, title: "Design", dependency: taskIds.buildId };
  const loopLocation = await postTask(lead, html, taskAddress, closingTheLoop);
  assert.match(loopLocation, /problem=loop/);

  let after = await readPage(lead);
  assert.doesNotMatch(after, /<strong>Self<\/strong>/, "the refused rename was not stored");
  assert.match(after, /Depends on: Design/, "Build still depends on Design");
  assert.doesNotMatch(after, /<span>Depends on: Build<\/span>/, "Design does not depend on Build");

  // Two tasks may share a dependency: Review and Build both depend on Design, and Launch on both.
  // That is a diamond, not a loop, so it is accepted.
  const dates = { startDate: "2026-01-06", dueDate: "2026-01-20" };
  await postTask(lead, after, taskAddress, { title: "Review", dependency: taskIds.designId, ...dates });
  after = await readPage(lead);
  const reviewId = taskIdByTitle(after, "Review");
  const launch = { title: "Launch", dependency: [taskIds.buildId, reviewId], ...dates };
  const launchLocation = await postTask(lead, after, taskAddress, launch);
  assert.match(launchLocation, /result=task-saved/, "a diamond of dependencies is accepted");

  // Design depending on Launch would close a loop three tasks long: Design, Launch, Build, Design.
  after = await readPage(lead);
  const launchId = taskIdByTitle(after, "Launch");
  const longLoop = { taskId: taskIds.designId, title: "Design", dependency: launchId };
  const longLoopLocation = await postTask(lead, after, taskAddress, longLoop);
  assert.match(longLoopLocation, /problem=loop/, "a loop through three tasks is refused");
}

async function emptyDescriptionsAreAccepted(lead, taskAddress) {
  let html = await readPage(lead);

  const project = await expectStatus(
    lead.post("/admin/projects/save", projectFields(html, { title: "No description plan", description: "" })),
    302);
  assert.match(project.location, /result=saved/);
  html = await readPage(lead, project.location);
  assert.match(html, /No description plan/);
  assertSuccessMessage(html, savedProjectMessage);

  const location = await postTask(lead, html, taskAddress, { title: "No description task", description: "" });
  assert.match(location, /result=task-saved/);
  assert.match(await readPage(lead, location), /<strong>No description task<\/strong>/);
}

async function messagesNeverRepeatTheAddressBar(lead) {
  const script = "<script>alert(1)</script>";

  // An unknown problem code gets the general sentence, and nothing else.
  const madeUpProblem = await readPage(lead, "/admin/projects?problem=" + encodeURIComponent(script));
  assert.deepEqual(shownMessages(madeUpProblem), [genericProblemMessage]);
  assert.ok(!madeUpProblem.includes(script), "the script from the address is not put into the page");

  // An unknown result code gets no message at all.
  const madeUpResult = await readPage(lead, "/admin/projects?result=" + encodeURIComponent(script));
  assert.deepEqual(shownMessages(madeUpResult), []);
  assert.ok(!madeUpResult.includes(script), "the script from the address is not put into the page");
}

async function filtersChooseWhichTasksShow(lead, taskAddress) {
  let html = await readPage(lead);
  const longAgo = { startDate: "2020-03-02", dueDate: "2020-03-03" };
  await postTask(lead, html, taskAddress, { title: "Late", status: "Planned", ...longAgo });
  await postTask(lead, html, taskAddress, { title: "Shipped", status: "Done", progress: "100", ...longAgo });
  const soon = { startDate: dateFromToday(2), dueDate: dateFromToday(3) };
  await postTask(lead, html, taskAddress, { title: "Soon", status: "Planned", ...soon });

  html = await readPage(lead);
  assert.match(html, /name="filter"/);
  for (const title of ["Late", "Shipped", "Soon"]) {
    assert.ok(scheduleShows(html, title), `with no filter the schedule shows ${title}`);
  }

  const overdue = await readPage(lead, "/admin/projects?filter=overdue");
  assert.match(overdue, /<option value="overdue" selected/, "the chosen filter stays selected");
  assert.ok(scheduleShows(overdue, "Late"), "an unfinished task past its due date is overdue");
  assert.ok(!scheduleShows(overdue, "Shipped"), "a finished task is not overdue");
  assert.ok(!scheduleShows(overdue, "Soon"), "a task due in the future is not overdue");

  const dueSoon = await readPage(lead, "/admin/projects?filter=next");
  assert.match(dueSoon, /Gantt timeline/);
  assert.ok(scheduleShows(dueSoon, "Soon"), "a task due in three days is due soon");
  assert.ok(!scheduleShows(dueSoon, "Late"), "a task due years ago is not due soon");
}

async function onlyTheTeamsLeadCanWrite(visitors, projectId, taskAddress) {
  const memberPage = await readPage(visitors.member);
  assert.match(memberPage, /Delivery Plan Revised/, "a member can read the team's project");
  assert.ok(!memberPage.includes('action="/admin/projects/'), "a member is shown no form that changes a project");

  for (const visitor of [visitors.siblingLead, visitors.otherTenant]) {
    const ownPage = await readPage(visitor);
    const intrusion = projectFields(ownPage, { id: projectId, title: "Intrusion", description: "" });
    await expectStatus(visitor.post("/admin/projects/save", intrusion), 404);
  }

  // The member is shown no project form, so their valid token comes from the sign-out form.
  // That proves the refusals below are about who they are, not about a missing token.
  const memberToken = antiForgeryField(findForm(memberPage, "/admin/logout"));
  const memberProject = { ...memberToken, id: projectId, teamId: "sms", title: "Intrusion", description: "" };
  await expectStatus(visitors.member.post("/admin/projects/save", memberProject), 404);
  const memberTask = {
    ...memberToken,
    title: "Sneaked in",
    ownerEmail: "member@example.test",
    status: "Planned",
    startDate: "2026-01-01",
    dueDate: "2026-01-10",
    progress: "0",
    description: "",
  };
  await expectStatus(visitors.member.post(taskAddress, memberTask), 404);
  await expectStatus(visitors.member.post(`/admin/projects/${projectId}/archive`, memberToken), 404);

  assert.doesNotMatch(await readPage(visitors.siblingLead), /Delivery Plan/, "a sibling team cannot see it");
  assert.doesNotMatch(await readPage(visitors.otherTenant), /Delivery Plan/, "another organization cannot see it");

  const ownerPage = await readPage(visitors.owner);
  assert.match(ownerPage, /Delivery Plan Revised/, "the parent organization's lead can see it");
  assert.doesNotMatch(ownerPage, /Intrusion|Sneaked in/, "none of the refused writes were stored");
}

async function archiveNeedsTheFormToken(lead, projectId) {
  const archiveAddress = `/admin/projects/${projectId}/archive`;
  const html = await readPage(lead);

  // A post without the token is what another website could send on a signed-in lead's behalf.
  await expectStatus(lead.post(archiveAddress, {}), 400);
  assert.match(await readPage(lead), /Delivery Plan Revised/, "the project is still there");

  const archived = await expectStatus(lead.post(archiveAddress, antiForgeryField(findForm(html, archiveAddress))), 302);
  assert.match(archived.location, /result=archived/);
  const after = await readPage(lead, archived.location);
  assertSuccessMessage(after, archivedMessage);
  assert.doesNotMatch(after, /Delivery Plan Revised/);
}

async function archivedProjectCannotBeChanged(lead, projectId, taskAddress) {
  // The archived project's forms are gone from the page, so the token comes from the sign-out form.
  const html = await readPage(lead);
  const token = antiForgeryField(findForm(html, "/admin/logout"));

  const rename = { ...token, id: projectId, teamId: "sms", title: "Back from the archive", description: "" };
  await expectStatus(lead.post("/admin/projects/save", rename), 404);

  const task = {
    ...token,
    title: "Added after archiving",
    ownerEmail: "member@example.test",
    status: "Planned",
    startDate: "2026-01-01",
    dueDate: "2026-01-10",
    progress: "0",
    description: "",
  };
  await expectStatus(lead.post(taskAddress, task), 404);
  await expectStatus(lead.post(`/admin/projects/${projectId}/archive`, token), 404);

  assert.doesNotMatch(await readPage(lead), /Back from the archive/);
}

/** Makes a database as the release before this one left it: the project tables exist, made at start-up. */
function writeDatabaseFromEarlierRelease(dataDirectory) {
  writeAccounts(dataDirectory);
  const database = new DatabaseSync(path.join(dataDirectory, "site.db"));
  database.exec(tablesFromEarlierRelease);
  const insertPlan = database.prepare(`
    INSERT INTO project_plans (id, team_id, title, description, actor, updated_utc)
    VALUES (?, ?, ?, ?, ?, ?)
  `);
  const planId = "a".repeat(32);
  const savedAt = "2026-11-25T18:00:00.0000000+00:00";
  insertPlan.run(planId, "sms", "Plan from before", "", "team-manager@example.test", savedAt);
  database.close();
}

async function earlierDatabaseStillStarts() {
  await stopSite();
  writeDatabaseFromEarlierRelease(upgradedData);
  await startSite(upgradedData);

  const lead = await signIn("team-manager");
  const html = await readPage(lead);
  assert.match(html, /Plan from before/, "the project saved by the earlier release is still shown");

  const created = await expectStatus(
    lead.post("/admin/projects/save", projectFields(html, { title: "Plan after upgrade" })),
    302);
  assert.match(created.location, /result=saved/, "new projects can be saved after the upgrade");
}

// ---------- Run ----------

async function runAllChecks() {
  buildFixture();
  writeAccounts(freshData);
  await startSite(freshData);

  await anonymousVisitorsAreRefused();
  reportPassed("anonymous visitors are refused");

  const visitors = {
    lead: await signIn("team-manager"),
    owner: await signIn("owner"),
    siblingLead: await signIn("sibling-manager"),
    member: await signIn("member"),
    otherTenant: await signIn("other-tenant"),
  };
  const lead = visitors.lead;

  const projectId = await leadCreatesAndRenamesAProject(lead);
  const taskAddress = `/admin/projects/${projectId}/task`;
  reportPassed("a team lead creates and renames a project, and the page confirms the save");

  const taskIds = await leadAddsTasksAndADependency(lead, taskAddress);
  reportPassed("a team lead adds tasks and makes one depend on another");

  await timelinePlacesBarsByDate(lead);
  reportPassed("the timeline places each bar by its start and due date");

  await timesAreReadable(lead);
  reportPassed("update times and history times are readable");

  await refusedProjectSaysWhy(lead);
  await refusedTaskSaysWhyAndStoresNothing(lead, taskAddress);
  reportPassed("a refused save says why and stores nothing");

  await dependencyLoopsAreRefused(lead, taskAddress, taskIds);
  reportPassed("a task cannot depend on itself, and dependencies cannot form a loop");

  await emptyDescriptionsAreAccepted(lead, taskAddress);
  reportPassed("a project and a task can be saved with an empty description");

  await messagesNeverRepeatTheAddressBar(lead);
  reportPassed("messages never repeat text typed into the address");

  await filtersChooseWhichTasksShow(lead, taskAddress);
  reportPassed("the overdue and due-soon filters choose which tasks show");

  await onlyTheTeamsLeadCanWrite(visitors, projectId, taskAddress);
  reportPassed("only the team's lead can write; other teams and organizations cannot see the project");

  await archiveNeedsTheFormToken(lead, projectId);
  reportPassed("archiving needs the form's anti-forgery token, and then hides the project");

  await archivedProjectCannotBeChanged(lead, projectId, taskAddress);
  reportPassed("an archived project cannot be renamed, given tasks or archived again");

  await earlierDatabaseStillStarts();
  reportPassed("a database from the earlier release starts cleanly and keeps its projects");

  console.log(`Projects E2E: ${passedCount} checks passed.`);
}

try {
  await runAllChecks();
} catch (error) {
  if (siteLog) {
    console.error(siteLog);
  }
  throw error;
} finally {
  await stopSite();
  fs.rmSync(fixtureRoot, { recursive: true, force: true });
}
