#!/usr/bin/env bash
# Run the solution on a disposable PostgreSQL 18 instance, including after init.
set -euo pipefail
cd "$(dirname "$0")"
container=''
cleanup() {
    if [[ -n "$container" ]]; then docker rm -fv "$container" >/dev/null; fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
export POSTGRES_PASSWORD
POSTGRES_PASSWORD=$(openssl rand -hex 24)
container=$(docker run --rm -d -e POSTGRES_PASSWORD -e POSTGRES_DB=test_disposable -p 127.0.0.1::5432 postgres:18)
port=$(docker port "$container" 5432/tcp)
if [[ ! "$port" =~ ^127\.0\.0\.1:[0-9]+$ ]]; then
    echo "Expected a loopback-only PostgreSQL endpoint" >&2
    exit 1
fi
for ((attempt=0; attempt<60; attempt++)); do
    if docker exec "$container" pg_isready -h 127.0.0.1 -U postgres -q; then break; fi
    sleep 1
done
docker exec "$container" pg_isready -h 127.0.0.1 -U postgres
export TEST_POSTGRES_CONNECTION_STRING="Host=127.0.0.1;Port=${port##*:};Database=test_disposable;Username=postgres;Password=$POSTGRES_PASSWORD"
unset POSTGRES_PASSWORD
dotnet test MyProject.slnx -c Release "$@"
