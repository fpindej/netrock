---
description: Run work in the background, on a schedule, or with retry later - a Hangfire recurring job (IRecurringJobDefinition) or a one-time job enqueued through IBackgroundJobClient, under Infrastructure/Features/*/Jobs.
user-invocable: true
---

Paths below are under `src/backend/MyProject.Infrastructure/Features/`.

## Recurring job

Copy `Jobs/RecurringJobs/ExpiredRefreshTokenCleanupJob.cs` (contract documented in `Jobs/IRecurringJobDefinition.cs`) and its test `src/backend/tests/MyProject.Component.Tests/Services/ExpiredRefreshTokenCleanupJobTests.cs`.

- Register it in `AddJobScheduling` (`Jobs/Extensions/ServiceCollectionExtensions.cs`) next to the existing jobs: `AddScoped<TJob>()` plus `AddScoped<IRecurringJobDefinition>(sp => sp.GetRequiredService<TJob>())`. These registrations come after the early `return` for `!options.Enabled`, so they only exist when scheduling is on. `UseJobScheduling()` discovers them.
- `JobId` is kebab-case and stable. It keys the Hangfire recurring job and the persisted pause state in `hangfire.pausedjobs`, so renaming it orphans both.
- Recurring jobs run through the static dispatcher `ExecuteJobAsync(string jobId)` in `Jobs/Extensions/ApplicationBuilderExtensions.cs`. Never change its signature: Hangfire persists the method reference. Each run gets a fresh scope switched to `TenantScope.System`, with logs tagged `ActorScope=System`.
- Jobs show in the admin UI at `/admin/jobs`. The Hangfire dashboard is at `/hangfire` on the API, in development only.

## One-time job

Copy `Email/Jobs/EmailDeliveryJob.cs` and its enqueue in `Email/Services/BackgroundEmailService.cs`. Do not copy `Jobs/Examples/ExampleFireAndForgetJob.cs`: it has no retry and no cancellation token.

- One-time jobs enqueued through `IBackgroundJobClient` bypass the dispatcher, so they run without its `TenantScope.System` switch and `ActorScope=System` log tag.
- `IBackgroundJobClient` is registered only when `JobScheduling:Enabled` is true, and `appsettings.Testing.json` sets it to false. A service that injects it needs a fallback registration; copy the branches in `AddEmailServices` (`Email/Extensions/ServiceCollectionExtensions.cs`).
- Arguments must be JSON-serializable and are persisted in the `hangfire` schema. Never pass `IServiceProvider`, `HttpContext` or `DbContext`. Treat payloads as sensitive data.
- A trailing `CancellationToken` parameter is injected by Hangfire (server shutdown). Pass `CancellationToken.None` in the enqueue expression.
- `[AutomaticRetry]` retries only when the method throws, and it re-runs the whole method. Let exceptions propagate and keep the job idempotent.
- Transactional email is already queued: `ITemplatedEmailSender.SendSafeAsync` -> `BackgroundEmailService` -> `EmailDeliveryJob`. Never wrap email sends in another job.

Config section: `JobScheduling { Enabled, WorkerCount }`.
