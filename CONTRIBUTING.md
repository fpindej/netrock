# Contributing to NETrock

> **Covers:** how to send bugs, ideas and code to the NETrock template repo. **Read this if:** you want to improve NETrock itself, not build your own app from it.

**TL;DR**
- Work in template form: never run init on the branch you open a PR from.
- Run the backend and frontend checks before every PR.
- Use Conventional Commits: `type(scope): imperative description`.
- Open an issue first for new dependencies, architecture, auth/permission or init script changes.

> **Security issues?** Report them privately, see [SECURITY.md](SECURITY.md).
>
> All participants are expected to follow the [Code of Conduct](CODE_OF_CONDUCT.md).

## Getting Started

1. **Fork the repository** and clone your fork. Prerequisites are in the [README Quick Start](README.md#quick-start).
2. **Do not run init on your PR branch.** Init renames the project, deletes the init scripts and template-only workflows, and commits by default, so the branch can no longer produce a template PR. Init itself is documented in [docs/initialization.md](docs/initialization.md).
3. **Read the docs.** At minimum, read [`CLAUDE.md`](CLAUDE.md) before making changes.

### Checking a change in the running app

The template form cannot run the full stack. For runtime or browser checks, instantiate a throwaway copy, then revert it:

1. Commit your changes (the reset below destroys uncommitted work) and record the commit:

   ```bash
   PRE_INIT_SHA=$(git rev-parse HEAD)
   ```

2. Instantiate without committing, building or launching Aspire (Windows: `.\init.ps1 -Name VerifyApp -Yes -NoCommit -NoBuild -NoAspire`), then run it:

   ```bash
   ./init.sh --name VerifyApp --yes --no-commit --no-build --no-aspire
   dotnet run --project src/backend/VerifyApp.AppHost
   ```

3. Stop Aspire and revert:

   ```bash
   git reset --hard "$PRE_INIT_SHA"
   ```

4. Delete what the reset leaves behind: untracked files, the gitignored `bin`/`obj` output under `src/backend/VerifyApp.*` and `src/backend/tests/VerifyApp.*`, and the Docker containers and volumes the run created.

Apply fixes in the template files, commit, and repeat if needed.

## Reporting Bugs and Ideas

Use the **Bug Report** or **Feature Request** form on [GitHub Issues](https://github.com/fpindej/netrock/issues). The forms ask for what is needed.

Not every feature belongs in a template. NETrock provides the foundation; features that are highly project-specific or tied to one business domain are better added after initialization.

## Submitting Code

1. **Create a branch** from `master`. Never push directly to `master`.
2. **Follow the conventions** in [`CLAUDE.md`](CLAUDE.md) and the path-scoped rules in [`.claude/rules/`](.claude/rules/) (`backend.md`, `frontend.md`, `infra.md`). Use the procedures in [`.claude/skills/`](.claude/skills/) when adding entities, endpoints or pages (type `/` to list them), and check [FILEMAP.md](FILEMAP.md) for change impact ("when you change X, also update Y").
3. **Keep the init scripts in sync.** `init.sh` and `init.ps1` must behave identically (same steps, messages, flags and exit codes, see [docs/initialization.md](docs/initialization.md)), so change both in the same PR. When you change README.md, SECURITY.md, CONTRIBUTING.md or the issue templates, check whether the project-neutral copies in `.init/overlay/` need the same change. Both scripts and the `Template identity` job use [the same file lists](.init/README.md). Add new template-only files, including session notes and screenshots, to `.init/cleanup.txt`. Check the generated docs in both workspace modes whenever you change shared instructions.
4. **Regenerate API types** after a backend API change with the `/gen-types` skill (`cd src/frontend && pnpm run api:generate`; no running API needed).
5. **Run all checks** before opening a PR (the commands in the `CLAUDE.md` Verification section, also listed in [Development: Verify Before a PR](docs/development.md#verify-before-a-pr)). The architecture tests run in `dotnet test` and fail it on dependency violations.
6. **Open a PR** against `master` and fill in the PR template.
7. **Use Conventional Commits**: `type(scope): imperative description`
   - `feat(backend): add webhook support`
   - `fix(frontend): prevent double-submit on login`
   - `docs: update deployment guide`

## Code Standards

The binding rules are the [`CLAUDE.md` Hard Rules](CLAUDE.md#hard-rules), for every change, human or AI-written. They live only there, so they cannot drift. PRs that do not follow them will be asked to change.

- Conventions and traps per stack: [`.claude/rules/`](.claude/rules/) (`backend.md`, `frontend.md`, `infra.md`).
- All tests pass, and behaviour changes come with tests.
- Update the docs when your change affects conventions, file maps or workflows.

## What Makes a Good Contribution

| Welcome | Discuss first (open an issue) | Probably not for the template |
|---|---|---|
| Bug fixes with tests that reproduce the issue | New dependencies (NuGet or npm packages, test frameworks) | Business-domain features (e-commerce, CMS, etc.) |
| Security improvements | Architectural changes | Alternative database providers |
| Performance improvements with benchmarks | New infrastructure services | Alternative frontend frameworks |
| Documentation improvements | Changes to the auth/permission system | Features that only apply to specific hosting providers |
| Test coverage for untested edge cases | Changes to the init script | |
| Accessibility improvements in the frontend | | |

## Questions?

- Open a [GitHub Discussion](https://github.com/fpindej/netrock/discussions)
- Join the [Discord](https://discord.gg/5rHquRptSh)

## License

By contributing, you agree that your contributions will be licensed under the [MIT License](LICENSE).

Back to the [README](README.md) / [docs index](README.md#documentation).
