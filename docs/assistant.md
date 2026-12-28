# Assistant deployment

Production defaults keep the assistant, workspace and personal credentials and saved history off. An installation with the assistant disabled can start without an assistant encryption key. Without key material, the server refuses encryption and decryption operations.

## Local development

After init, the operator opens **Platform → Assistant settings**. Review the daily limits and turn on **Help assistant**. Development allows workspace keys, so a platform key is optional. To pay from the platform account, choose the provider and model under **Platform connection** and save a key. Saving sends nothing to the provider. **Test connection** makes one billable platform request.

Use a separate ordinary account as the [workspace owner](multitenancy.md#workspace-role-levels-and-delegation). The platform operator has no workspace access by default. Owners have all local assistant permissions and can grant individual permissions to members through local roles.

The development catalog includes GPT-5.4 mini. GPT-5.4 and Claude Opus 4.6 additionally require `assistant.premium`. The UI flags those two models and Claude Sonnet 4.6 before use. These warnings use exact model IDs and do not estimate charges for custom deployments. Daily limits count requests, not money. Check [OpenAI pricing](https://developers.openai.com/api/docs/pricing/) or [Anthropic pricing](https://platform.claude.com/docs/en/about-claude/pricing) for current rates.

The Web API reads the development catalog from `appsettings.Development.json`. Edit that catalog and restart the API to change approved models or destinations. Never send a provider key to an untrusted gateway. Set `Assistant__Enabled=false` on the API and restart it to override local setup. Aspire clears `ANTHROPIC_CUSTOM_HEADERS` for the local API. When starting the API directly, unset it before launch or the enabled Anthropic catalog will fail startup validation. Development omits the optional effort parameter for compatibility with Haiku. Production still requires explicit configuration.

Init gives the API a unique `UserSecretsId` and stores `Assistant:Enabled` and a dedicated random `Assistant:EncryptionKey` in .NET User Secrets for the current OS user. The same store holds separate development keys for `Authentication:Jwt:Key` and `Authentication:ExternalProviders:EncryptionKey`. User Secrets are local plaintext development storage outside Git. Keep the key stable for the lifetime of the database. A different developer or machine does not inherit it.

For a fresh local database on a second machine, or if init reports that setup failed, run this once from the initialized repository with the .NET SDK installed. **Do not overwrite a key for an existing database.** Restore the original key instead. Older projects without a UserSecretsId also need `dotnet user-secrets init --project src/backend/MyProject.WebApi` and the development provider catalog.

```bash
printf '{"Assistant:Enabled":"true","Assistant:EncryptionKey":"%s"}' "$(openssl rand -base64 32)" |
  dotnet user-secrets set --project src/backend/MyProject.WebApi
```

## Prepare the deployment

1. Generate a dedicated random secret for this deployment. Use at least 32 random bytes encoded as Base64. Store it in your deployment secret manager and inject it into the API as `Assistant__EncryptionKey`. Every API instance that shares a database needs the same value. Startup fails if the assistant is enabled and the secret is missing or shorter than 32 characters after trimming.
2. Keep the encryption secret separate from provider API keys, the OAuth encryption key, the database and its backups. Never put it in a frontend environment variable, a committed settings file, shell history or a ticket. Keep a recoverable copy in the secret manager. See the [OWASP secrets management guide](https://cheatsheetseries.owasp.org/cheatsheets/Secrets_Management_Cheat_Sheet.html).
3. Review the database migration below before starting an upgraded deployment. Configure the approved providers and models identically on every API instance.

The following Bash example assumes the secret manager has already exported the encryption secret. Replace the example model IDs with models available to your account. The API appends the protocol path to each base URL.

```bash
: "${Assistant__EncryptionKey:?Inject the assistant encryption secret first}"
export Assistant__Enabled=true
export Assistant__Providers__Primary__Protocol=Anthropic
export Assistant__Providers__Primary__BaseUrl=https://api.anthropic.com
export Assistant__Providers__Primary__Models__0=approved-model
export Assistant__Providers__Secondary__Protocol=OpenAI
export Assistant__Providers__Secondary__BaseUrl=https://api.openai.com
export Assistant__Providers__Secondary__Models__0=standard-model
export Assistant__Providers__Secondary__Models__1=advanced-model
export Assistant__Providers__Secondary__PremiumModels__0=advanced-model
export Assistant__Providers__Secondary__RestrictedModels__0=advanced-model
export Assistant__AllowWorkspaceKeys=false
export Assistant__AllowPersonalKeys=false
export Assistant__History__Enabled=false
```

`Anthropic` uses streaming Messages at `/v1/messages`. `OpenAI` uses streaming Chat Completions at `/v1/chat/completions`. The official .NET SDKs send credentials using Bearer authorization. Check that custom gateways accept this header and the SDK’s API version before upgrading. Anthropic-compatible gateways must include named events and usage in both message start and message delta. Unset `ANTHROPIC_CUSTOM_HEADERS` for the API process. The SDK would otherwise forward those headers to every Anthropic destination. OpenAI-compatible gateways must accept `stream_options.include_usage`. Use HTTPS for deployed services. Only approve trusted destinations. Each endpoint receives the selected provider credential and the submitted context, including prior exchanges when continuing a saved chat. Review the provider's data retention policy separately.

The optional `Default` connection uses `Assistant__Model`, `Assistant__Protocol` and `Assistant__BaseUrl`. To manage its API key through your secret manager, inject `Assistant__ApiKey`. For models with additional access requirements, use named providers and avoid also exposing those models through an unrestricted alias or `Default`.

## Choose who pays

| Payer | Who manages the key | How a member uses it |
| --- | --- | --- |
| Platform | An operator in **Platform → Assistant settings** or the deployment secret manager | Select an available platform model. |
| Workspace | An owner in **Workspace → Assistant → Workspace API keys** | Select the workspace key with the local `assistant.workspace_keys` grant. |
| Personal | The account holder in the workspace overview, with removal also available in account **Settings** | Select a personal key with `assistant.personal_keys` and both personal-key switches enabled. |

Every source requires `assistant.use`, a current membership, both assistant switches, the model grants and remaining quota. Only the server catalog defines destinations, protocols, models and tiers. Workspace settings can narrow access. In multiple-workspace mode, tiered models on either a platform or workspace key also require `Assistant__AllowSharedTieredModels=true`.

To allow workspace funding in production, set `Assistant__AllowWorkspaceKeys=true` on every API instance. The operator can enable the assistant without supplying a platform credential. The owner signs in recently with a password to add or replace a key. Use a provider account dedicated to that workspace. A save takes effect immediately and never contacts the provider. To verify it, review the payer and model and confirm **Send test**. The test sends one fixed question, discards the answer and consumes the same four budgets as a normal request. Testing requires the owner to have working chat access. A platform operator cannot inspect or test workspace credentials through platform settings.

Removing a key clears the secret and rotates the revision. The empty record prevents a stale form from recreating it. Removal remains available after the server disables workspace keys or removes a provider. Revoke the key at the provider separately. After a conflict or lost response, reload before deciding whether to save or test again. A test may already have incurred a charge.

### Client compatibility and saved chats

Read member status to get platform `models` with `platformKeyRevisions`, `workspaceModels` with `workspaceKeyRevisions`, and `personalModels` with the caller’s usable personal key revisions from the personal-keys endpoint. Send the exact provider, model, expected membership, `fundingSource` (`Platform`, `Workspace` or `Personal`) and `credentialRevision`. Discard stale selections. Never retry with a different payer. Older clients may omit both new fields to request platform billing or supply only `personalKeyRevision` for personal billing. Combining the protocols fails validation.

Saved chats retain their original payer and destination. After rotation, an explicit confirmation may send the chat’s old `previousCredentialRevision` alongside the new `credentialRevision` for the same payer, provider, endpoint, protocol and model. The next successful append records the new revision. If the destination changed or access is unavailable, start another chat. Older clients can continue a pinned platform or personal chat only while the matching credential is current.

## Grant and test access

- Grant `assistant_settings.manage` to platform operators who manage the deployment switch and credentials. This permission alone does not grant user chat access.
- Grant `assistant.use` to the appropriate workspace roles and assign those roles to members. Each provider's `PremiumModels` and `RestrictedModels` lists contain exact IDs from its `Models` list. A model in either list additionally requires `assistant.premium` or `assistant.restricted`, respectively. The example's `advanced-model` requires all three permissions.
- For platform billing, save the approved connection in **Platform → Assistant settings**, enter the provider API key over HTTPS, set daily limits and turn on the runtime switch. **Test connection** sends a fixed question and counts toward the daily limits. Verify access with a limited user as well as an operator. Switching providers preserves the previous encrypted credential. The credentials card lists additional saved connections. Revoke a key there without changing the default. An endpoint or protocol change requires a matching credential.
- To permit personal credentials, set `Assistant__AllowPersonalKeys=true` and allow personal keys in the workspace policy and grant `assistant.personal_keys` on a local role. Users still need the base and model permissions. In the workspace overview, **Test connection** shows the first authorized model for that provider and requires confirmation. The test sends one fixed question using the saved personal key, consumes quota and discards the reply. Users can list and remove their own saved keys with only a signed-in session, even after losing every assistant permission or workspace membership.
- Operators can turn personal keys off and on in **Platform → Assistant settings** without a restart. Server configuration always wins:

  | `Assistant__AllowPersonalKeys` | Runtime default | Operator can turn on |
  |---|---|---|
  | `true` | On | Yes |
  | `false` | Off | No. A hard server off |
  | Unset | Off | Only with `Assistant__AllowPersonalKeyOptIn=true` |

  The development settings set `AllowPersonalKeyOptIn`. Production never allows the opt-in implicitly. An explicit off value saved through the API while the server blocks personal keys stays off if the server later permits them. Turning personal keys off stops answers in flight on every connection, hides personal models and blocks saving, testing and using personal keys. It never deletes saved keys. Owners can still remove them. Turning keys back on restores the saved keys without re-entry. When personal keys are on, the runtime switch can be turned on without a deployment key, for deployments where every user supplies their own.
- To permit saved conversations, set `Assistant__History__Enabled=true`, allow history in the workspace and grant `assistant.history` locally. Set `Assistant__History__RetentionDays` to 1–365 days. The default is 30. Review the retention period with users before enabling persistence.

Workspace owners can narrow deployment settings under **Workspace → Assistant**. Review [budget and payer rules](tenant-boundaries.md#assistant) before enabling multiple workspaces. In particular, shared credentials for tiered models need explicit operator opt-in in that mode.

The environment switch overrides the runtime switch. Turning the assistant off stops access but does not revoke a credential with the upstream provider. Revoke compromised credentials at the provider immediately. Keep request headers, request bodies and provider payloads out of logs and tracing.

A question counts toward the daily limits when it is reserved, before the provider is called. All three payers share the same deployment, account, workspace and workspace-account limits. Each reservation also increments the current UTC day’s counter for its workspace, payer, provider and model. Counters track requests, not tokens or monetary spend. The workspace audit records credential changes and test reservations without questions, answers or secrets. While the provider answers, the API rechecks the switch, the connection, the member's grants and the selected credential revision. It does this every two seconds, before streaming more text once two seconds have passed since the last check, and before returning the answer. A failed check, including a failed database read, cancels the provider request. The request then ends with `assistant_not_available` and the count is not refunded. No answer is returned and nothing is saved to history. Text streamed before the failed check may already have reached the client.

## Upgrade and rotate secrets

For an existing installation, back up the database, turn off the runtime switch and generate a migration using your initialized project names. Review the SQL and apply the migration through your deployment process before enabling the feature.

```bash
dotnet ef migrations add AssistantPlatform \
  --project src/backend/MyProject.Infrastructure \
  --startup-project src/backend/MyProject.WebApi \
  --output-dir Persistence/Migrations
```

From v3.2.0, expect two empty tables, `auth.AssistantWorkspaceKeys` and `auth.AssistantFundingUsage`. Generate the migration against your existing snapshot. Drain old servers, run the [database preparation](multitenancy.md) command as the schema owner to install the migration, forced row security and runtime grants, then start the upgraded API before the new client. Keep the existing installation mode, assistant encryption secret, policy and grants. Review local roles for pre-existing claims named `assistant.workspace_keys` before opting in. The new permission is never imported during cutover. No platform or personal key is copied.

Explicitly funded turns use version 2 of the sealed workspace history metadata. Older servers cannot read these chats, including chats upgraded from version 1 by an explicit send. A binary rollback can hide them until the new server returns. Stop retention jobs during recovery and preserve the database and matching encryption secret. Test backup restoration before rollout. Restoring a pre-upgrade backup discards later changes. Avoid mixed-version writers.

Check the changes to assistant settings and usage, credential storage, conversations and exchanges. Existing installations may already have some of these tables. For v2.6.3 installations, follow the [workspace cutover](workspace-cutover.md) to move eligible saved conversations before the first owner accepts.

Upgrading from 2.6.2 or earlier adds one nullable boolean column, `AssistantSettings.PersonalKeysEnabled`, for the runtime personal key switch. Generate a migration as above, for example `AssistantPersonalKeySwitch`. Leave existing rows null. Projects initialized earlier also need `"AllowPersonalKeyOptIn": true` in the `Assistant` section of `appsettings.Development.json` to opt in locally. Published images exclude that file. Null follows server configuration, so an existing deployment keeps its behavior: `Assistant__AllowPersonalKeys=true` stays on until an operator turns it off, and `false` or unset stays off. Changing personal keys is audited under `AdminConfigureAssistant` with the change only, never a key.

Earlier releases derived the operator credential key from `Authentication__ExternalProviders__EncryptionKey`. The assistant now reads only `Assistant__EncryptionKey`. Provision a fresh secret and re-enter or replace previously saved provider keys after upgrading. Leave OAuth configuration unchanged. If a development key protected real credentials, rotate those credentials upstream as well.

Operator credentials, workspace keys, personal keys and conversation data use AES-256-GCM with separate HKDF purposes. Ownership, revision, timestamps and usage counters remain available for authorization, retention and quotas. Encryption protects stored content. A running API instance with the secret can decrypt it.

**Changing the assistant encryption secret does not re-encrypt stored data.** Before rotating it, plan a tested migration of saved conversations and credentials or explicitly agree to discard them. Preserve the previous secret for rollback and recovery of older backups. Drain old API instances before switching secrets. Re-entering provider keys alone cannot recover saved history.

## Local navigation and job controls

Type “Open Settings”, “otevři Nastavení” or “Take me to Jobs” to open a page available to your account. The assistant matches these commands locally. The model cannot follow links or execute commands.

An open chat can follow you to Home, Settings or Profile. The app checks your account and the original workspace membership again before showing the panel or **Resume chat** on a phone. On desktop, choose **Minimize chat** to use the page and **Resume chat** to return to the same draft. The panel minimizes automatically if it covers the control you tab to. Account pages never supply a page label to questions. On workspace pages, open the information next to the composer to inspect or remove the workspace label and check daily requests.

Chats start in temporary mode. To keep future messages, open **History** and choose **New saved chat**. The expanded view shows recent chats alongside the composer when space permits. You can return to a temporary chat and its draft in the same tab. Reloading clears temporary messages and unsent drafts. Reopen saved conversations from **History**. Owners can see whether the deployment permits saving independently of the workspace preference. The daily request counter includes temporary questions too.

The composer shows who pays and identifies higher-cost models. A new chat prefers an eligible standard model. If only higher-cost choices are available, choose explicitly. Confirm before first use of a personal or workspace key. A saved conversation with previous exchanges keeps its original connection. If its key rotates, review the replacement before continuing. If the connection becomes unavailable, start another chat to choose a different one.

“Inspect jobs” opens the Jobs page for authorized accounts. Use the platform page to review schedules and perform permitted actions. The workspace assistant has no job tool or action approval endpoint.
