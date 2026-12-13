#!/usr/bin/env bash
# Regenerates src/frontend/src/lib/api/v1.d.ts without a running API.
# 1. Runs the skip-by-default Api.Tests export test (Testing env, InMemory DB) with OPENAPI_EXPORT_PATH set,
#    which writes /openapi/v1.json from the in-process host to a temp file.
# 2. Runs openapi-typescript on that file with the same options as `pnpm run api:generate`, then prettier.
# Works in the un-initialized template and in derived projects (no Docker, database or ports).
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd)"
frontend="$root/src/frontend"
output="./src/lib/api/v1.d.ts"

shopt -s nullglob
projects=("$root"/src/backend/tests/*.Api.Tests/*.Api.Tests.csproj)
shopt -u nullglob
if [[ ${#projects[@]} -ne 1 ]]; then
  echo "gen-types: expected one src/backend/tests/*.Api.Tests project, found ${#projects[@]}" >&2
  exit 1
fi

if [[ ! -x "$frontend/node_modules/.bin/openapi-typescript" ]]; then
  echo "gen-types: frontend dependencies missing, run 'pnpm install' in src/frontend first" >&2
  exit 1
fi

workdir="$(mktemp -d)"
trap 'rm -rf "$workdir"' EXIT
spec="$workdir/v1.json"

echo "gen-types: exporting the OpenAPI document via ${projects[0]#"$root"/}"
if ! OPENAPI_EXPORT_PATH="$spec" dotnet test "${projects[0]}" \
  --filter "FullyQualifiedName~OpenApiDocumentExportTests" --nologo >"$workdir/test.log" 2>&1; then
  cat "$workdir/test.log" >&2
  echo "gen-types: export failed - fix the backend build or the test host, never hand-edit v1.d.ts" >&2
  exit 1
fi

if [[ ! -s "$spec" ]]; then
  cat "$workdir/test.log" >&2
  echo "gen-types: the export test ran but wrote no document (was it skipped or filtered out?)" >&2
  exit 1
fi

cd "$frontend"
pnpm exec openapi-typescript "$spec" -o "$output"
pnpm exec prettier --write "$output"
