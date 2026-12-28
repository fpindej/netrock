# Workspace design: approved target

Review the running screen at 1440px, then check short viewports, narrow phones, both languages and both modes. Keep 14px body text and 44px touch targets.

## Responsive layout

Use internal padding so the canvas can reach the browser edges. Allow 16px of space beside phone content, 24px on tablets, 36px on desktop and 48px on large desktops. Align the footer avatar with the Settings icon and the account name with its label.

Home, Profile and Settings use the same `WorkspaceGrid`. Center the content within the space beside the sidebar and cap it at 100rem. At 54rem of usable width, switch from one column to two equal tracks with a 20px gap. Keep the page heading and summary aligned to the outer edges of those tracks. Tables retain their wider canvas.

- Settings on phones puts sign-in controls before history and keeps deletion last. Desktop and wide screens pair appearance with activity on the left and security with account deletion on the right. Expanding history should not displace the security controls.
- Home on wide screens keeps figures in a single row across the grid. The two lower panels share a baseline. Group consecutive sign-ins by actor and local day, retaining individual times. Upcoming jobs link to their detail pages. Workspace search opens the command palette independently of the assistant.
- Users on desktop keeps the invitation action beside the heading and search inside the results card. Below 44rem of results width, switch to rows. A user without a name needs only one visible email address.

## Interaction checks

Use the [workspace browser checks](../../src/frontend/README.md#workspace-browser-checks) with synthetic data. Review the real routes alongside the fixtures. Keep account data, provider secrets and chat content out of screenshots.

| Workflow | What to check |
| --- | --- |
| Sign-in, registration, recovery, verification and OAuth callback | Exercise missing and expired links, failed verification loads and mismatched passwords. Keep the error beside the field and clear it once corrected. A long invitation address must wrap at 320px. |
| Home, Profile and Settings | Navigate the sidebar, account menu and command palette by keyboard. Check both the avatar and initials. Keep phone controls aligned with other fields. Escape returns focus to the country picker. |
| Users, Roles, Jobs, Audit and Providers | Follow a filtered list into a detail page and back. Try a long role name, an 820px tablet with the sidebar open and an invitation in landscape. Keep confirmation and cancellation reachable by scrolling the dialog. |
| Assistant, history and provider settings | Test the panel and tab with long messages. Rename and delete a saved chat by keyboard. Check pending and revoked keys, long provider labels and access loss during a response. |
| Public and signed-in error boundaries | Read the recovery action in both languages and follow it with the keyboard. Check that the signed-in navigation remains usable. |

Check English and Czech with Iris, Pine and Lagoon in both modes. Include a narrow phone (320px), short landscape (568 by 320), tablet (768 to 820px), desktop (1440px) and wide desktop (2560px). Vary permissions independently of role names. Include a member, a limited administrator, a read-only viewer and an operator. Check disabled features and denied access separately from empty data.

Use one page h1, h2 for sections and h3 for subsections. Preserve the named navigation landmark. Inputs, menu rows and command results have a 44px minimum height on coarse pointers. Keep these changes when regenerating shadcn components. Verify keyboard focus and reduced motion in the browser.

## Current data limits

Count active failed and retrying jobs separately from paused jobs. Link a single failure to its detail and multiple failures to the filtered list. When results are unavailable, show unknown instead of reporting zero. Show the audit total only for operators with audit access but no job access. Show recent users and invitations with `users.view`, and the invitation action only with `users.manage` as well. Omit accounts with unknown creation dates from recent users. Fall back to personal activity when neither recent users nor shared activity is available. Keep the account summary when no reliable operational summary is available.

## Look

- Canvas: `--background`, sidebar on the same canvas behind one hairline. Use `--card` for content surfaces.
- Cards: radius about 14 to 16px, hairline border, very soft shadow (`0 3px 8px` at 2 to 3 percent), padding about 20 to 24px, gap 12 to 16px. The same card everywhere.
- Page title: about 30 to 32px, semibold to bold, tight tracking (-0.03em or tighter). One muted line under it. No rules under headers.
- Card title: 15 to 16px, semibold. Rows inside cards: label left, muted time or value right, hairline between rows, 44px or taller.
- Secondary and suggestion actions are soft grey pills. One primary (accent) button per view at most. Controls about 12px radius.
- Accent only for the current nav icon, links and arrows, the assistant mark and the primary action. Red only for a real problem, on the figure itself.
- One focal point per screen, generous empty space, no decorative gradients, no boxes inside boxes.
- All colors from semantic tokens, so all three palettes work in light and dark.

## Sidebar

- Combine the brand and workspace selector into one header control before search. Keep the mark in the collapsed rail. Show the app name above the selected workspace. Drop an exact app prefix only when the short name is unique. Keep full names in the menu and accessible label. Offer a filter for more than eight destinations and a direct link for a single membership with no other choices.
- On workspace pages put the selected workspace and local links first. Keep a single active destination, including filtered activity, paged members and the roles anchor. Separate Account and Platform with the usual hairlines. Show the workspace name in the mobile bar. The rail, drawer and command palette use the same local destinations.
- Keep the selected workspace on account and platform pages in this tab. The mobile bar identifies the application on those pages. In the sidebar and command palette, label Home as Account overview (Přehled účtu) while a workspace is selected. Leave invitations and ownership offers on that page.
- Start Overview with a useful action. Owners can manage members and roles. Keep grouped permissions under View my access and put copyable identifiers in Technical details. Never infer a member’s role from the permissions they hold.
- Workspace roles use the same ladder, peer groups and responsive permission grid as platform roles. Use real ranks, including zero, and distinguish role permissions from ownership. The workspace supplies the available grants.
- Without a selected workspace start with the brand, picker when available, Home and Profile. Show Assistant when the user has access. It opens the panel or returns to the expanded tab. Group Users and Roles under Administration. Group Jobs, Audit log, Providers and assistant settings under Platform. Keep Settings at the bottom. Permission to manage assistant settings is independent of permission to chat.
- Item: icon plus label, about 40px high (44px on touch), radius about 10 to 12px. Current item: quiet neutral fill, semibold label, accent icon. No start bar, no accent-coloured fill. It must still read as selected at a glance: fill clearly visible on the canvas and stronger than hover.
- "Dashboard" becomes "Home" ("Domů" in Czech) with a house icon. The /dashboard URL stays.
- Keep search, account, language and theme reachable without adding visual weight: search is an icon button in the brand row next to the collapse button (Cmd/Ctrl+K unchanged); the account is one row under Settings, and its menu holds email, language, light/dark, keyboard shortcuts and log out.

## Home

- Show the local date and a time-of-day greeting. Include the first name when available. Reserve the greeting's height during loading. On desktop keep the search shortcut on the right. Show the assistant trigger only when available to this user.
- Keep the account summary for every audience. Prioritize email verification, then link to two-factor setup if needed. Otherwise confirm the verified email.
- Show a compact row of figures above the two panels. Keep the numbers aligned and omit figures the user cannot access. On phones keep the figures in one row, followed by the list and actions.

| Audience | Figures | List | Actions |
| --- | --- | --- | --- |
| Member | Profile completeness, two-factor status, active sessions | Personal activity | Edit profile, manage security, view activity |
| Administrator | Users, pending invitations, roles | Recent users | Find a user, invite a user, review roles |
| Platform operator | Recurring jobs, failing jobs, active providers | Recent activity and upcoming runs | Review jobs, open audit log, manage providers |

Choose one view from the user's permitted destinations. Check platform operations first, then administration, then personal tasks. Keep other authorized destinations in the sidebar. Assistant configuration alone does not select the platform view. See [current data limits](#current-data-limits) for partial access and unavailable results.

## Other pages

- Same header pattern: title, one muted line, actions at the right.
- Lists and details use the same card and the same hairline rows. Labels and values share a row instead of one bordered box per field.
- Signed-out screens: same canvas, one centred card, same title style, brand mark on top, no marketing panel.

## Assistant

- Use a floating panel about 400px wide on desktop and a full screen on phones. Show the workspace in the header. Keep the model picker beside Send with a readable name, payer and any higher-cost warning. Group options by provider and payer. Ask for explicit confirmation before charging a personal key.
- Show a short greeting and starter questions on an empty chat. Identify temporary or saved mode and disclose external processing above the composer. Let users inspect sharing details, remove page context and check request usage before sending.
- Show recent chats alongside the conversation when the expanded view has room. Otherwise open History inside the same panel. Explain retention before creating a saved chat and never copy temporary exchanges into it.
- Measure the space inside the dialog. Below 30rem of available height, let the entire conversation scroll together so the header and composer cannot squeeze out the transcript. In taller panels the transcript scrolls independently. Keep the underlying workspace still.
- Expand opens the Assistant tab inside the workspace. The sidebar stays available, and phones keep the navigation bar. When navigating to Home, Settings or Profile, hide the chat until the original account and workspace membership pass fresh checks. Return to the panel on desktop or offer Resume chat on phones. Let desktop users minimize the panel and resume on the same page. Minimize if the panel covers a newly focused keyboard control. Leave focus on that control and keep the panel open during ordinary scrolling. Closing the tab returns to the original page. Discard private state on access loss or a change of workspace or membership.

The platform switch defaults to off. Only an authorized operator can change it at runtime. Check access on the server for every request and stop active responses when disabled. This applies to personal credentials too. Search, navigation and native workflows remain usable independently.

## Review a new workflow

Before implementation, sketch the primary task at desktop and phone widths. Identify the data source, permission checks, empty view and recovery path. Reuse an existing pattern where it fits. Record unresolved product decisions on the issue.

| Workflow | First view | Detail and recovery |
| --- | --- | --- |
| Users | Search, one invitation action, results and pagination | Preserve list position on return. Separate account details, roles, history and destructive actions. |
| Roles | Ordered levels with ties and scope visible | Preview consequences before save. Support keyboard placement and recovery from stale edits. |
| Platform | Jobs, audit and providers each have a focused list | Keep filters and scroll position. Distinguish current state from last outcome. |
| Account | Profile, appearance, security and activity grouped by task | Support direct links to security and activity. Keep deletion separate. |
| Authentication | Stable brand row and one form | Allow scrolling on short phones. Keep errors near fields and preserve safe input on retry. |

Review the implementation at 1440px and attach sanitized evidence to the pull request. Include a narrow phone, a short landscape viewport and a dark example. Check English and Czech, keyboard focus, touch, reduced motion and all three palettes. Show the empty, failure and restricted-access cases relevant to the task. Record any unverified cases explicitly.

## Administration and platform grids

Use the same centered 100rem workspace for these routes and Home. Choose columns from the space remaining beside the sidebar. At 64rem, Roles places authority and rank guidance in a 22rem rail. On narrower screens, show the operator first and keep the rules after the ladder.

Job detail reserves a rail for operators who can act. Hide that rail for viewers. Phone rows retain the schedule, last run, next run and status. Audit opens filters for a filtered URL. Providers keeps saved status visible while credentials are collapsed. Opening a row must never change its configuration.

## Identifying people, workspaces and roles

Lead with the name or address the viewer may see. For an unavailable address, show a generic member label and the local membership reference. Never resolve a masked address through the platform directory. The account ID identifies the person across the platform. A membership ID identifies one enrollment in one workspace.

Use `EntityId` for technical references. Routine rows lead with the name, status and role. A disclosure reveals the selectable ID and its copy action. The overview keeps both identifiers in Technical details. Add short references only where names or masked addresses are ambiguous. Replace the short reference with the full value on expansion and use the exact value if suffixes collide. Keep full IDs in support and sensitive confirmations. Never use a suffix, role label or name as a request target.

Keep exact references visible in ownership and removal confirmations. Preserve immutable audit references even after a rename or removal. Show related account links only with permission to view accounts. Job names may fall back to their stable keys. Assistant settings use provider and model names directly. Never add a copy control for saved credentials.

## Home regression examples

Chromium renders these [workspace fixtures](../../src/frontend/README.md) with a fixed local clock, synthetic accounts and stubbed responses. Review Home as a member, a limited administrator and an operator with a failed job. At 320px, also check an operator with an unknown job outcome. The invitation count opens the pending subset of Users. Account guidance stays visible even when the count is zero.

## Control inventory

Start with the existing component that owns the interaction. Keep permissions, data fetching and recovery in its feature. Extract a shared control when another workflow needs the same behavior.

| Task | Existing implementation | How to extend it |
| --- | --- | --- |
| Title and toolbar | PageHeader on Users and Roles | Give the page one h1. Put the primary action in the actions snippet. An empty snippet collapses for read-only access. Keep search and filters beside their results. |
| Paired panels | WorkspaceGrid on Home and Settings | Use primary and secondary for the two tasks. Place supporting content below each. The 54rem breakpoint measures the canvas after the sidebar. Align panels only when they form one row of comparable content. |
| Forms and validation | AuthShell, Form.Field and FieldError | Keep labels visible. Focus the first invalid input, expanding its section first. Keep passwords, codes and provider keys out of stored drafts. |
| Results and details | UserTable, Pagination and ReadOnlyNotice | Use linked names, preserve masking on phone rows and explain unavailable actions next to their controls. Keep the current query when paging. |
| Status | Badge and a labeled status dot | Include a text equivalent for each status. Distinguish an unavailable count from zero and an unknown outcome from success. |
| Confirmation | Dialog and AlertDialog | Name the affected object. Give Cancel an explicit path back to the trigger. Keep a failed action available for retry. Clear sensitive input on dismissal. |
| Loading, empty and failed | LoadingSpinner, Skeleton, EmptyState and ErrorState | Reserve the space a result needs. Show an empty state only after a successful read. Retry the affected resource and leave siblings available. |

Use the palette variables in themes.css and the semantic utilities in tailwind.css. Cards use rounded-xl and shadow-card. The canvas uses 20px vertical gaps on small screens and 24px from the small breakpoint. Keep body copy at 14px, use tabular figures and let translated labels wrap. Use the focus-visible ring in base.css, allow 44px for touch targets and keep movement optional under reduced motion.

### Motion

[Watch the motion guide](motion.html) by opening the file locally. Play at 1× first. Try the same interaction several times in a row. A person should be able to follow what moved without waiting to act again. Use slow playback to inspect the path and reversals. The guide illustrates the timings below with three seconds between actions for observation. That pause applies only to the guide.

These timings are product choices. [IBM Carbon](https://www.carbondesignsystem.com/building-blocks/foundations/motion/overview) recommends restrained motion for repetitive tasks. [Material’s duration and easing guide](https://m1.material.io/motion/duration-easing.html) relates duration to travel and size, with shorter exits where appropriate. [Apple’s motion guidance](https://developer.apple.com/design/human-interface-guidelines/motion) favors precise feedback tied to the action. Follow [WCAG 2.2 SC 2.3.3](https://www.w3.org/WAI/WCAG22/Understanding/animation-from-interactions.html) by respecting the system preference for reduced motion.

Use motion to show what changed, where a panel came from or which control is active. If the user already has that information, keep the surface still. Start with the shared components and [animation utilities](../../src/frontend/src/styles/animations.css).

| Interaction | Behavior |
| --- | --- |
| Pressing a button | Move down 1px on press. Keep keyboard focus, disabled state and the action immediate. |
| Opening a disclosure | Use `group-open:rotate-180 motion-safe:transition-disclosure` on the chevron. Rotate over 200ms. Show the content immediately so focus can move into it. |
| Switching mode or toggling a setting | Move the indicator with the 320ms `ease-control` spring sampled from Anime.js. Restore saved state without motion. Only the switch thumb and mode indicator may overshoot slightly. |
| Resizing the desktop sidebar | Change the rail and its reserved space together over 280ms. Keep hover feedback fast at 150ms. |
| Opening a dialog or drawer | Use `panel-motion` on both surface and backdrop. Set their initial and closed styles with `panel-hidden:` so a quick reversal continues from the current position. Open in 260ms and close in 160ms. Dialogs fade and scale from 98%. Drawers travel from their actual edge, including in right-to-left layouts. |
| Opening the desktop assistant or sending a message | Use `motion-safe:animate-rise` once for the panel or pending turn, 4px over 240ms. Keep history and streaming text still. |

Keep pages visible through sign-in and navigation. Never wait for animation before refreshing a session, changing focus or removing restricted content. Announce loading immediately and reveal visual progress only after 150ms. Avoid page fades, staggered tables, replay on hydration and motion on background refresh.

**When adding an interaction** choose the nearest pattern above. For example, a new tab strip can move one active marker while its content updates immediately. A copy action can briefly change the icon alongside an accessible confirmation. Keep state visible without relying on motion. Prefer CSS transforms and opacity. Add a new timing only when an existing pattern fails the task.

**Verify in a browser** with normal and reduced motion. Check the first render, rapid reversal, keyboard focus and the settled position. For overlays, check both the portal and backdrop. Inspect computed timing and travel because generated classes can silently omit a direction or override a duration. Under reduced motion, reach the same final state immediately.

<!-- {INIT_TEMPLATE} -->

## Template visual references

Use [the interactive study](workspace-study.html) to review the three permission levels and the assistant. The study uses sample data.

| Reference | What to check |
| --- | --- |
| [Member](study-member.png) · [Administrator](study-administrator.png) · [Operator](study-platform-operator.png) | Target content and proportions for each permission set |
| [Assistant study](study-assistant.png) | Optional panel with sample data |
| [Desktop](preview/home.png) · [Dark](preview/dark.png) · [Phone](preview/mobile.png) · [Sign-in](preview/login.png) | Current implementation with a local test account and the assistant disabled |

- [Settings on phones](preview/settings-mobile.png) · [Desktop](preview/settings-desktop.png) · [wide screens](preview/settings-wide.png) · [Dark example](preview/settings-dark.png)
- [Home on wide screens](preview/home-wide.png)
- [Users on desktop](preview/users-desktop.png) · [switch to rows](preview/users-mobile.png)
- [Assistant tab](preview/assistant-shell-1440.png) · [phones](preview/assistant-shell-375.png)
- [Roles](preview/roles.png)
- [Job detail](preview/job-detail.png) · [Phone rows](preview/jobs-phone.png) · [Audit](preview/audit.png) · [Providers](preview/providers.png)
- [member](preview/home-member-1440.png) · [limited administrator](preview/home-admin-1440.png) · [operator with a failed job](preview/home-operator-1440.png) · [320px operator with an unknown outcome](preview/home-operator-320.png)
- Sign-in, registration, recovery, verification and OAuth callback - Reset [before](preview/polish/reset-before.png) and [after](preview/polish/reset-after.png)
- Home, Profile and Settings - [Profile with touch input](preview/polish/profile-touch.png)
- Users, Roles, Jobs, Audit and Providers - Invitation [before](preview/polish/invite-before.png) and [after](preview/polish/invite-after.png)
- Assistant, history and provider settings - Landscape chat [before](preview/polish/chat-before.png) and [after](preview/polish/chat-after.png)

| Synthetic example | Before | After |
|---|---|---|
| Two members with the same masked address | [Full IDs on every row](preview/polish/members-before.png) | [Labeled membership references](preview/polish/members-after.png) |
| Czech workspace activity at 320px | [Short labels](preview/polish/activity-before.png) | [Expanded actor and target IDs](preview/polish/activity-after.png) |

<!-- {INIT_END} -->
