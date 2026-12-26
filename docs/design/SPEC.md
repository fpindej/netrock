# Workspace design: approved target

Use [the interactive study](workspace-study.html) to review the three permission levels and the assistant. The study uses sample data. Compare the running screen with the corresponding reference at 1440px, then check short viewports, narrow phones, both languages and both modes. Keep 14px body text and 44px touch targets.

| Reference | What to check |
| --- | --- |
| [Member](study-member.png) · [Administrator](study-administrator.png) · [Operator](study-platform-operator.png) | Target content and proportions for each permission set |
| [Assistant study](study-assistant.png) | Optional panel with sample data |
| [Desktop](preview/home.png) · [Dark](preview/dark.png) · [Phone](preview/mobile.png) · [Sign-in](preview/login.png) | Current implementation with a local test account and the assistant disabled |

## Responsive layout

Use internal padding so the canvas can reach the browser edges. Allow 16px of space beside phone content, 24px on tablets, 36px on desktop and 48px on large desktops. Align the footer avatar with the Settings icon and the account name with its label.

Home, Profile and Settings use the same `WorkspaceGrid`. Center the content within the space beside the sidebar and cap it at 100rem. At 54rem of usable width, switch from one column to two equal tracks with a 20px gap. Keep the page heading and summary aligned to the outer edges of those tracks. Tables retain their wider canvas.

- [Settings on phones](preview/settings-mobile.png) puts sign-in controls before history and keeps deletion last. [Desktop](preview/settings-desktop.png) and [wide screens](preview/settings-wide.png) pair appearance with activity on the left and security with account deletion on the right. Expanding history should not displace the security controls. [Dark example](preview/settings-dark.png).
- [Home on wide screens](preview/home-wide.png) keeps figures in a single row across the grid. The two lower panels share a baseline. Group consecutive sign-ins by actor and local day, retaining individual times. Upcoming jobs link to their detail pages. Workspace search opens the command palette independently of the assistant.
- [Users on desktop](preview/users-desktop.png) keeps the invitation action beside the heading and search inside the results card. Below 44rem of results width, [switch to rows](preview/users-mobile.png). A user without a name needs only one visible email address.

## Implementation order

1. Review the sidebar, Home and sign-in together. Keep the approved layout stable as live data replaces the study figures.
2. Apply the same spacing and hierarchy to user search, invitations and account details. Check long names, empty results, errors and restricted permissions before extending the layout to roles, jobs and providers.
3. Group profile and settings around account tasks. Preserve security and activity deep links.
4. Integrate the assistant only when the server reports it available to the user. Disabling it must remove all entry points, including the Home prompt.

## Current data limits

Count active failed and retrying jobs separately from paused jobs. Link a single failure to its detail and multiple failures to the filtered list. When results are unavailable, show unknown instead of reporting zero. Show the audit total only for operators with audit access but no job access. Show recent users and invitations with `users.view`, and the invitation action only with `users.manage` as well. Omit accounts with unknown creation dates from recent users. Fall back to personal activity when neither recent users nor shared activity is available. Keep the account summary when no reliable operational summary is available.

## Look

- Canvas: `--background`, sidebar on the same canvas behind one hairline. White (`--card`) surfaces only for content.
- Cards: radius about 14 to 16px, hairline border, very soft shadow (`0 3px 8px` at 2 to 3 percent), padding about 20 to 24px, gap 12 to 16px. The same card everywhere.
- Page title: about 30 to 32px, semibold to bold, tight tracking (-0.03em or tighter). One muted line under it. No rules under headers.
- Card title: 15 to 16px, semibold. Rows inside cards: label left, muted time or value right, hairline between rows, 44px or taller.
- Secondary and suggestion actions are soft grey pills. One primary (accent) button per view at most. Controls about 12px radius.
- Accent only for the current nav icon, links and arrows, the assistant mark and the primary action. Red only for a real problem, on the figure itself.
- One focal point per screen, generous empty space, no decorative gradients, no boxes inside boxes.
- All colors from semantic tokens, so all three palettes work in light and dark.

## Sidebar

- Order: brand; Home, Profile, Assistant (only when available to this user); hairline, "Administration": Users, Roles; hairline, "Platform": Jobs, Audit log, Providers; Settings alone at the bottom. Existing permission checks decide what appears.
- Item: icon plus label, about 40px high (44px on touch), radius about 10 to 12px. Current item: quiet neutral fill, semibold label, accent icon. No start bar, no accent-coloured fill. It must still read as selected at a glance: fill clearly visible on the canvas and stronger than hover.
- "Dashboard" becomes "Home" ("Domů" in Czech) with a house icon. The /dashboard URL stays.
- The study leaves out search, account, language and theme. Keep them reachable without adding visual weight: search is an icon button in the brand row next to the collapse button (Cmd/Ctrl+K unchanged); the account is one row under Settings, and its menu holds email, language, light/dark, keyboard shortcuts and log out.

## Home

- Header: date in small muted text; "Good morning / afternoon / evening, {first name}"; one summary line with the most important true statement for this user. At the right, a white pill "Ask a question", only when the assistant is enabled for this user. The greeting must not visibly change after load.
- Aim for three authorized figure cards in one row (label, large value). No sparklines, icons or helper paragraphs.
- Then two equal panels with recent activity and upcoming runs on the left and authorized actions on the right.

| Audience | Summary (first that is true) | Figures | List | Actions |
|---|---|---|---|---|
| Member | an open setup step; else "Your email is verified" | Profile, Sign-in (2FA on/off), Sessions | Your activity | Your account: Edit profile, Manage security, View activity |
| Administrator | pending invitations | Users, Invitations, Roles | Recent users | Administration: Find a user, Invite a user, Review roles |
| Platform operator | a failing recurring job | Recurring jobs, Last run failed (red above 0), Providers | Recent activity (audit) | Platform: Review failed job, Open audit log, Manage providers |

- The view follows permissions, never role names: platform permissions first, then administration, then member. Show one view per person. Keep additional destinations in the sidebar. With partial permissions, missing figures and actions are dropped and the rest fill the row.
- An open account step (for example two-factor off) appears as the summary line with a link to the relevant setting. There is no separate next-steps checklist.
- Real data only. A figure the API cannot supply is left out, never guessed from one page of results.
- On phones: figures stay three across in compact form, then list, then actions. Keep the same outer grid as Settings on wide screens.

## Other pages

- Same header pattern: title, one muted line, actions at the right.
- Lists and details use the same card and the same hairline rows. Labels and values share a row instead of one bordered box per field.
- Signed-out screens: same canvas, one centred card, same title style, brand mark on top, no marketing panel.

## Assistant

- Floating panel at the bottom right on desktop (about 400px wide, card radius, stronger shadow), full screen on phones. Header with mark, title, expand and close; muted disclosure line; the answer; suggested questions as grey pills; composer with accent border, a removable page chip on the left and "Read only" on the right.
- Expand opens the [Assistant tab](preview/assistant-shell-1440.png) inside the workspace. The sidebar stays available, and [phones](preview/assistant-shell-375.png) keep the navigation bar. Switching pages keeps the chat and draft in memory. Closing the tab returns to the original page.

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

Compare the implementation with the study at 1440px and attach sanitized evidence to the pull request. Include a narrow phone, a short landscape viewport and a dark example. Check English and Czech, keyboard focus, touch, reduced motion and all three palettes. Show the empty, failure and restricted-access cases relevant to the task. Record any unverified cases explicitly.

## Administration and platform grids

Use the same centered 100rem workspace for these routes and Home. Choose columns from the space remaining beside the sidebar. At 64rem, [Roles](preview/roles.png) places authority and rank guidance in a 22rem rail. On narrower screens, show the operator first and keep the rules after the ladder.

[Job detail](preview/job-detail.png) reserves a rail for operators who can act. Hide that rail for viewers. [Phone rows](preview/jobs-phone.png) retain the schedule, last run, next run and status. [Audit](preview/audit.png) opens filters for a filtered URL. [Providers](preview/providers.png) keeps saved status visible while credentials are collapsed. Opening a row must never change its configuration.

## Home regression examples

Chromium renders these [workspace fixtures](../../src/frontend/README.md) with a fixed local clock, synthetic accounts and stubbed responses. Compare the [member](preview/home-member-1440.png), [limited administrator](preview/home-admin-1440.png), [operator with a failed job](preview/home-operator-1440.png) and [320px operator with an unknown outcome](preview/home-operator-320.png). The invitation count opens the pending subset of Users. Account guidance stays visible even when the count is zero.

## Control inventory

Start with the existing component that owns the interaction. Keep permissions, data fetching and recovery in its feature. Extract a shared control when another workflow needs the same behavior.

| Task | Existing implementation | How to extend it |
| --- | --- | --- |
| Title and toolbar | PageHeader on Users and Roles | Give the page one h1. Put the primary action in the actions snippet. An empty snippet collapses for read-only access. Keep search and filters beside their results. |
| Paired panels | WorkspaceGrid on Home and Settings | Use primary and secondary for the two tasks. Place supporting content below each. The 54rem breakpoint measures the canvas after the sidebar. Align panels only when they form one row of comparable content. |
| Forms and validation | AuthShell, Form.Field and FieldError | Keep labels visible. Focus the first invalid input, expanding its section first. Keep passwords, codes and provider keys out of stored drafts. |
| Results and details | UserTable, Pagination and ReadOnlyNotice | Use linked names, preserve masking on phone rows and explain unavailable actions next to their controls. Keep the current query when paging. |
| Status | Badge and StatusIndicator | Include a text equivalent for each status. Distinguish an unavailable count from zero and an unknown outcome from success. |
| Confirmation | Dialog and AlertDialog | Name the affected object. Give Cancel an explicit path back to the trigger. Keep a failed action available for retry. Clear sensitive input on dismissal. |
| Loading, empty and failed | LoadingSpinner, Skeleton, EmptyState and ErrorState | Reserve the space a result needs. Show an empty state only after a successful read. Retry the affected resource and leave siblings available. |

Use the palette variables in themes.css and the semantic utilities in tailwind.css. Cards use rounded-xl and shadow-card. The canvas uses 20px vertical gaps on small screens and 24px from the small breakpoint. Keep body copy at 14px, use tabular figures and let translated labels wrap. Use the focus-visible ring in base.css, allow 44px for touch targets and keep movement optional under reduced motion.
