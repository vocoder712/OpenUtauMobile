---
name: opum-ui-design
description: Apply OPUM’s Material 3 Expressive conventions when editing or reviewing Avalonia UI in OpenUtauMobile.
---

# OPUM UI

- OPUM owns its Avalonia themes. Keep shared control states in `Themes/OpenUtauMobile/Controls` and reusable roles in `Styles/Components` under the same theme. Feature styles stay local. Keep Fluent/Semi dependencies out.
- Use dynamic `Sem.Color.*` brush pairs and `Sem.Value.*` for typed colors. Preserve nested `ThemeVariantScope` overrides.
- Reuse `SegmentedList` for grouped lists. All `SegmentLeadingIcon` containers share one theme color pair. Keep trailing actions distinct.
- Buttons already provide a foreground-based state layer, focus ring and disabled fade. Avoid duplicating these in page styles.
- Modals use `PopupDialogControl` with `PopupDialogRoot` and one `DialogShell`. The host and base class handle viewport limits. Set width and optional height profile independently on the root.
- Keep the footer outside body scrolling. `DialogActionRow` and `DialogActionRows` preserve explicit groups on resize. Labels wrap within equal-width actions. `DialogActions` is a legacy single row.
