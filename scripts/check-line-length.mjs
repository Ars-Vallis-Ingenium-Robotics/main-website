// Fails when a listed file has a line longer than the limit in CONTRIBUTING.md.
//
// Only files that have been brought up to the readability standard are listed.
// When you bring another file up to it, add the file or its folder below.
//
// Run from anywhere:  node scripts/check-line-length.mjs
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const maxLineLength = 120;

// Files, and folders whose every file is checked. Paths are from the repository root.
const checkedPaths = [
  "deploy/backup",
  "scripts/check-line-length.mjs",
  "src/AviSite.Web/Components/Pages/Admin/Projects.razor",
  "src/AviSite.Web/Components/Projects",
  "src/AviSite.Web/Endpoints/ProjectPlanEndpoints.cs",
  "src/AviSite.Web/Store/ProjectPlanRules.cs",
  "src/AviSite.Web/Store/ProjectPlans.cs",
  "src/AviSite.Web/wwwroot/css/projects.css",
  "tests/backup",
  "tests/e2e/projects.mjs",
];

const scriptFolder = path.dirname(fileURLToPath(import.meta.url));
const repositoryRoot = path.resolve(scriptFolder, "..");

/** Every file at or under the path. A path that does not exist is a mistake in the list above. */
function filesUnder(relativePath) {
  const fullPath = path.join(repositoryRoot, relativePath);
  if (!fs.existsSync(fullPath)) {
    throw new Error(`${relativePath} is listed in check-line-length.mjs but does not exist`);
  }
  if (fs.statSync(fullPath).isFile()) {
    return [relativePath];
  }

  const entries = fs.readdirSync(fullPath, { withFileTypes: true });
  const files = [];
  for (const entry of entries) {
    files.push(...filesUnder(path.join(relativePath, entry.name)));
  }
  return files;
}

/** One line of output for each line in the file that is too long. */
function longLinesIn(relativePath) {
  const text = fs.readFileSync(path.join(repositoryRoot, relativePath), "utf8");
  const problems = [];
  const lines = text.split("\n");
  for (let index = 0; index < lines.length; index += 1) {
    // Count characters, not bytes, so an accented letter or a dash counts once.
    const length = [...lines[index].replace(/\r$/, "")].length;
    if (length > maxLineLength) {
      problems.push(`${relativePath}:${index + 1} is ${length} characters long`);
    }
  }
  return problems;
}

const files = checkedPaths.flatMap(filesUnder);
const problems = files.flatMap(longLinesIn);

if (problems.length > 0) {
  console.error(problems.join("\n"));
  console.error(`\n${problems.length} line(s) over ${maxLineLength} characters. See CONTRIBUTING.md.`);
  process.exit(1);
}
console.log(`Line length: ${files.length} files checked, none over ${maxLineLength} characters.`);
