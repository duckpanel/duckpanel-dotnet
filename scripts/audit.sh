#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
node -e '
  const project = require("node:fs").readFileSync("src/Duckpanel/Duckpanel.csproj", "utf8");
  if (/<PackageReference\b/.test(project)) {
    console.error("Duckpanel core must have no PackageReference.");
    process.exit(1);
  }
'
dotnet list package --vulnerable --include-transitive --format json | node -e '
  const report = JSON.parse(require("node:fs").readFileSync(0, "utf8"));
  if (report.logs?.length || report.projects.some(project => project.frameworks?.length)) {
    console.error(report);
    process.exit(1);
  }
  console.log("No vulnerable packages found.");
'
