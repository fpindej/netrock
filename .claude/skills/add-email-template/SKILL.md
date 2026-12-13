---
description: Send a new kind of email or notification - a Fluid (Liquid) template trio in Infrastructure/Features/Email/Templates, a model record in EmailTemplateModels.cs, the renderer allow-list and an EmailTemplateNames constant.
user-invocable: true
---

Copy the invitation email end to end:

- Templates: `src/backend/MyProject.Infrastructure/Features/Email/Templates/invitation.liquid`, `invitation.subject.liquid`, `invitation.text.liquid`.
- Model: `InvitationModel` in `src/backend/MyProject.Application/Features/Email/Models/EmailTemplateModels.cs`.
- Name constant: `src/backend/MyProject.Application/Features/Email/EmailTemplateNames.cs`.
- Call site: `SendSafeAsync(EmailTemplateNames.Invitation, ...)` in `src/backend/MyProject.Infrastructure/Features/Admin/Services/AdminService.cs`.
- Tests: `src/backend/tests/MyProject.Component.Tests/Services/FluidEmailTemplateRendererTests.cs` (subject, HTML variable injection, text variant).

## Couplings and traps

- Names are kebab-case. Model properties map to snake_case Liquid variables (`OrderNumber` -> `order_number`).
- Model properties must be `string` or `string?` (`AllowListMemberAccessStrategyTests.EmailModels_ExposeOnlyStringProperties`).
- Add the model type to `FluidEmailTemplateRenderer.AllowedModelTypes` (`Infrastructure/Features/Email/Services/FluidEmailTemplateRenderer.cs`). Templates can read only allow-listed types, and every other object renders as nil so `ToString()` never leaks. `RendererOptions_AllowEveryEmailModelType` fails when a model is missing.
- The `.liquid` file is an HTML fragment injected into `_base.liquid` through `{{ body | raw }}`. Use inline styles: email clients drop `<style>` in fragments. The templates are embedded by the `Features\Email\Templates\*.liquid` glob in `MyProject.Infrastructure.csproj`, so no csproj edit is needed.
- The HTML body is encoded with `HtmlEncoder.Default`. The subject and plain-text body are not encoded, so the subject must never contain raw user input.
- `{{ app_name }}` comes from `EmailOptions.FromName` automatically.
- Rendered emails, links included, are persisted as Hangfire job payloads (`EmailDeliveryJob`). Put nothing secret in them beyond the intended link.
- Update the template list in the Email row of `docs/features.md`.
