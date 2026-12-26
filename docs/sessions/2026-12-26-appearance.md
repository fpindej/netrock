# Appearance and workspace experiment

**Date** 2026-12-26
**Scope** #759 in #757, part of #758

## Appearance

Settings uses one registry for the default and available palettes. A single entry hides the picker. See [Customize appearance](../development.md#customize-appearance) for the extension points. The existing display mode and the palette are independent browser preferences.

![Ink and Iris in light mode](assets/2026-12-26-appearance/iris.png)

![Midnight and Lagoon in dark mode](assets/2026-12-26-appearance/lagoon.png)

## Verification

The frontend suite passed with 1,456 tests. Lint and production build passed. Type checking reported nine existing warnings and no errors. Chromium checks covered both modes for each palette, rendered controls and keyboard use. Two signed-in tabs synchronized palette and mode changes. A single-palette configuration also passed the focused checks.

## Follow-up concept

This mockup uses sample data. The shell, dashboard and assistant are separate workstreams under #758. No AI provider is part of the appearance change.

![Operator Home with a contextual help panel, design study](assets/2026-12-26-appearance/concept.png)
