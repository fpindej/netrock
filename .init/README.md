# .init (template only)

`init.sh` and `init.ps1` consume this folder and delete it at the end of a successful run.

- `overlay/` holds project-neutral versions of files that carry the template's identity. Init copies every file in it over the same path at the repository root before the rename and placeholder passes, so `MyProject` and `{INIT_*}` tokens in these files are rewritten like any other file.
- `remove.txt` lists identity files that init deletes (one repository-relative path per line).
- A line holding `{INIT_IF_SINGLE}` or `{INIT_IF_MULTIPLE}` is kept only for that workspace mode: init strips the token from the selected mode's lines and deletes the other mode's lines whole. Use it in any file init rewrites (the overlay README, AppHost `appsettings.json`). A leftover token fails the placeholder check.

When you change README.md, SECURITY.md, CONTRIBUTING.md or the issue templates of the template, check whether the overlay needs the same change.
