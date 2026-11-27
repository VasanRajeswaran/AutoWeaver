# AutoWeaver — project instructions

AutoWeaver is a WPF (.NET 9) desktop app. Build with `dotnet build`. Rendered screenshots of most windows come from
`bin/Debug/net9.0-windows/AutoWeaver.exe --ui-layout-check` (written to `ui-checks/`); use them to verify UI changes
visually instead of relying on the source alone.

## UI design standards (mandatory for every page, dialog and component)

These are permanent rules, not suggestions. Every new or changed UI must follow them.

### One design system
- All styling comes from `Themes/DesignSystem.xaml` (tokens, brushes, control styles) and the helpers in `UiTheme.cs`
  (`UiTheme.Button`, `Card`, `PageTitle`, `SectionTitle`, `Help`, `Banner`, `Badge`, ...). Do not hard-code colours,
  radii, font sizes or one-off control templates in a window. If something is missing, add a token or shared style
  there and use it everywhere.
- Settings belong in the unified **Preferences window** (File › Preferences, Ctrl+,; `SettingsWindow.cs`, pages registered
  in `MainWindow.Settings.cs`). There is no Settings menu.
  A new setting is a section on an existing page or a new page there, never a separate settings window or a menu-only
  toggle. Windows that are also settings pages derive from `HostableWindow` (dialogs owned via `DialogOwner`,
  save-and-close via `Accept`, start-up work via `WhenShown`).

### Buttons
- Every button looks the same: one neutral grey face, the same border, text colour, padding, radius and the same
  hover / pressed / focused / disabled states. The style keys `Primary`, `Danger`, `Subtle`, `Secondary` exist only for
  compatibility and differ in size at most (regular or compact), never in colour.
- No red "delete" buttons, no blue "primary" buttons. Meaning comes from the label (and a confirmation dialog for
  destructive actions).
- Selected states of segmented choices / toggles use the neutral `Face.Selected` / `Border.Selected`, not a colour fill.

### Shape and decoration
- No coloured vertical lines, strips or accent borders on the left (or any side) of cards, rows, panels, notifications
  or navigation items. Show grouping with a tint, an icon, indentation or a header instead.
- No pill or capsule shapes (badges, tags, chips, filters, counters, numbered markers). Use minimally rounded
  rectangles: `ChipRadius` (3) for chips and badges, `ControlRadius` (5) for controls, `CardRadius` / `PopupRadius` (6)
  for cards, dialogs, menus and popups.
- Keep surfaces quiet: no decorative borders, nested containers, heavy shadows or gradients used as ornament. Subtle
  vertical shading on controls and rows is part of the system; colourful gradients are not.

### Colour
- Neutral palette first. Semantic colours (`Success`, `Warning`, `Error`, `Info`) only for meaning: errors, warnings,
  operational status. The accent marks focus, an "on" state and the current tab, not decoration.
- Information colours (e.g. step-kind icon tiles, group colours) stay muted and secondary to text.

### Typography and layout
- Hierarchy: `PageTitle` (20) → `SectionTitle` (15) → body (13) → `Label` / `HelpText` (12) → `CaptionText` (11).
  Sentence case for labels and descriptions; no all-caps except navigation group captions.
- Spacing from the tokens (`Space.*`, `Pad.Card`, `HostableWindow.PagePadding`); align icons and text on shared
  baselines; keep the compact density of the steps list and toolbars.
- Dialogs: the caption is the window title only — no repeated heading inside the dialog and no status badge. Body text,
  then identically styled buttons on the right.

### Menus and wording
- Menu bar: File · Record · Step · Run · Browser · Tools · Agents · View · Help. Menus hold commands, not settings:
  a preference goes in File › Preferences (per-workflow options such as Natural Mouse-Wheel Scrolling may stay in Run).
- Menu items use Windows title case with short words lowercase ("Move to Group", "Record a Step Here"). Add "…" only
  when the command needs more input before it acts (a file, a choice or a confirmation): "Open Workflow…",
  "Delete Saved Workflow…", "Preferences…". Order by frequency; destructive commands last in their group.
- Headings, labels and descriptions use sentence case. Window headings use `UiTheme.PageTitle`, never a hard-coded size.

### Motion and accessibility
- Subtle, short transitions only (≈100–300 ms for state changes; the logo draw-on is the one longer moment). Respect
  `SystemParameters.ClientAreaAnimation` (skip animations when Windows has them off). Never block input on animation.
- Keep contrast readable, every control reachable by keyboard with a visible focus ring, and accessible names on
  icon-only controls.

### Verification
- After UI changes, run the layout check and inspect the affected screenshots for clipping, alignment and states.
  Say plainly what could not be verified visually (for example menus, hover states or live-browser screens).
