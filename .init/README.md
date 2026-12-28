# Template files used by init

Both scripts and the Template identity job share two lists of literal, repository-relative files. Use forward slashes, one path per line. A leading `#` starts a comment.

- `remove.txt` lists the identity files removed in step 2.
- `cleanup.txt` lists the template files removed in step 12. Add new upstream captures, dated session notes, session assets and bootstrap files here. Keep entries for the lists themselves. Unlisted neighbors stay in place.
- Entries under `overlay/` also supply replacement files in step 2. Keep the targets in sync with their template counterparts. Init applies the name and configuration passes to the copies.
- A line containing `{INIT_IF_SINGLE}` or `{INIT_IF_MULTIPLE}` survives only in that mode. Markdown may wrap the token in an HTML comment at the start of the line, as in the frontend README.
- In shared guidance, put template-only sections between standalone `<!-- {INIT_TEMPLATE} -->` and `<!-- {INIT_END} -->` lines. Do not nest blocks. Keep application instructions outside them.

Run `node .init/check-output.mjs <generated-directory> <name> <single|multiple>` from the template to check a disposable initialized copy. See [initialization](../docs/initialization.md#what-init-keeps).
