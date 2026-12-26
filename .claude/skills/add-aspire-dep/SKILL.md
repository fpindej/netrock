---
description: Add a container dependency to local dev - a broker, cache, mail, storage or database resource the API needs, added to the Aspire AppHost (MyProject.AppHost/Program.cs, Directory.Packages.props, AppHost csproj).
user-invocable: true
---

Copy the RustFS resource in `src/backend/MyProject.AppHost/Program.cs` (parameters, pinned image tag, named data volume, `WaitFor` plus `WithEnvironment` on the api resource). For a dev-only resource, copy the MailPit block. Generic Aspire resource APIs are covered by the `aspire` plugin.

## Packages

- The version goes in `src/backend/Directory.Packages.props`; the AppHost `.csproj` gets a versionless `PackageReference`.
- `Aspire.Hosting.*` packages share the version of `Aspire.Hosting.AppHost`. `CommunityToolkit.Aspire.Hosting.*` packages have their own version line, so do not align a toolkit resource to the Aspire.Hosting version.
- Keep `Aspire.Hosting.AppHost` a literal version. CI reads it with sed to pin the Aspire CLI, and the AppHost uses `AspireCliInvocationMode` `DnxPinned`, which pairs the CLI with that version.

## AppHost wiring

- Ports derive from the frontend base port: `frontendPort + N`. +3 to +10 are taken (+9 and +10 by Aspire itself), so the next free offset is +11, which widens the port range: follow the port offsets row in FILEMAP.md.
- Credentials go through `builder.AddParameter(name, secret: true)`, with dev defaults under `Parameters` in `src/backend/MyProject.AppHost/appsettings.json`.
- Stateful resources use `.WithDataVolume("{INIT_PROJECT_SLUG}-{INIT_VOLUME_ID}-<name>-data")` (init substitutes the slug and installation ID) and a pinned `.WithImageTag(...)`.
- Dev-only resources go inside `if (builder.ExecutionContext.IsRunMode)`, like pgAdmin and MailPit.
- Wire config into the API with `.WithEnvironment("Section__Key", resource.Resource.X)` and `.WaitFor(resource)`. A resource that fails blocks the whole stack through `WaitFor` (see the comment on the RustFS volume).

## API side

- Add standalone defaults to `src/backend/MyProject.WebApi/appsettings.Development.json` pointing at the AppHost's container ports, so an API started on its own next to the AppHost needs no env vars. New config keys follow /add-env-var (`.claude/skills/add-env-var/SKILL.md`).
- If the API depends on the resource at runtime, consider a health check in `src/backend/MyProject.WebApi/Extensions/HealthCheckExtensions.cs` (precedent: S3).

## Lists that name the resources

Update `docs/development.md`: the resource list under "Local Development (Aspire)", and the diagram and port table under "Services and ports".

A build does not prove the resource starts: run the stack as CLAUDE.md Verification describes.
