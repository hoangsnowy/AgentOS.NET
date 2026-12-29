# AgentOS.NET Design System

> Single source of truth for the AgentOS.NET desktop UI. Read this before adding any screen,
> component, or style. If a value isn't here, it goes through a **token** — never a magic number.

## North star

**An operating system for agents — a desktop world, authentic GNOME / Adwaita.** AgentOS.NET isn't a
dashboard with a sidebar; it's a *desktop metaphor*: a wallpaper, a top bar, the GNOME Dash, CSD
draggable/resizable windows, **virtual workspaces**, a full-screen **Activities overview**, and a
GDM lock/sign-in. Every feature is an **app** you launch into a window, not a route you navigate to.

**The desktop boots to a clean EMPTY wallpaper — no desktop icons, no widgets, no auto-opened
window.** Apps live only in the Dash + the Activities overview; the glanceable control plane is the
**Home app** (pinned first: a composer that starts a run in one click, recent runs, and an admin setup checklist computed from real state), NOT a desktop widget. Analytics + budget live in **Insights** (unpinned, one click from Home). (DesktopWidgets was tried and removed — GNOME
has no desktop widgets. **Do not re-add them.**)

Three feelings, in priority order:

1. **Familiar OS** — anyone who's used GNOME knows where things are. Top bar = Activities + active
   title + clock + status/quick-settings. Dash = launch pinned apps + running-app dots (focused =
   wider accent pill). Windows = stronger shadow when focused, Adwaita CSD controls (min/max/close),
   drag, resize, minimize, grab-a-maximized-window-to-restore.
2. **Calm enterprise** — low-chroma single accent (`#3584e4`), small radii, flat surfaces, restrained
   shadows. It runs all day without fatigue. Color carries *state*, never decoration.
3. **A touch of motion** — alive, not sterile: windows scale-in, the wallpaper drifts, the focused
   dock dot grows to a pill. The Dash is flat — **no magnify-on-hover** (that's macOS/KDE, not GNOME).
   Motion is a reward, never a blocker (`prefers-reduced-motion` kills all of it).

When a design decision is ambiguous, resolve it in that order: **familiar > calm > playful.** A
playful flourish that hurts familiarity or calm loses.

## Where the system lives (the actual source)

| Layer | File | Rule |
|---|---|---|
| **Tokens** | `src/AgentOs.Web/wwwroot/app.css` `:root` block | Every color/space/radius/font/shadow/motion value. Components reference `var(--…)` only. |
| **Theme axes** | same file, `:root[data-theme]` + `:root[data-wallpaper]` | `data-theme` = light \| dark (color). `data-wallpaper` = enterprise-light/dark \| aurora \| midnight \| sunset (bg + glass). Orthogonal — any theme × any wallpaper. |
| **Components** | `src/AgentOs.Web.Shell/UI/*.razor` (primitives + shell host) | The vocabulary. Reuse before you invent. (`TopBar.razor` is the one UI piece still under `AgentOs.Web/Components/UI`.) |
| **Icons** | `src/AgentOs.Web.Shell/UI/Icon.razor` (+ [icon-map.md](icon-map.md)) | One monochrome 24×24 Lucide-style set, `currentColor`. Never inline an `<svg>` or emoji in a page. |
| **Theme JS** | `src/AgentOs.Web/wwwroot/theme.js` | `agenticTheme.*` — persists + applies theme/wallpaper/glass to `<html>` data-attrs. |
| **KC login skin** | `infra/keycloak/themes/agentos/login/` | Mirrors these tokens so sign-in matches the shell. |

## Tokens (the contract)

Don't memorize values — reference these names. Full list in `app.css`; the families:

- **Surfaces**: `--bg`, `--bg-2`, `--bg-3`, `--bg-sunk`, plus role aliases `--surface-0..3` and the
  chrome surfaces `--bg-topbar/-titlebar/-toolbar/-statusbar/-sidebar`.
- **Borders**: `--line`, `--line-strong` (= `--border-subtle`, `--border-strong`).
- **Text**: `--txt`, `--txt-soft`, `--txt-dim`, `--txt-faint`, `--txt-on-accent` (= `--text-primary`
  … `--text-disabled`). Four levels of emphasis — pick by hierarchy, don't hand-pick greys.
- **Accent**: `--accent` `#3584e4` (dark `#62a0ea`) + `-hover` / `-active` / `-soft`. **One** accent;
  do not introduce a second brand hue.
- **State**: `--ok` `--warn` `--err` `--idle` (= `--state-success/-warning/-danger/-info`). Color
  = state only.
- **Contrast (4.5:1, WCAG AA)**: the plain hues are for lines, dots and icons. **White text on a colour** sits on
  `--accent-fill` (+ `-hover` / `-active`) or `--err-fill`; **colour as text** is `--accent-text`, `--ok-text`,
  `--warn-text`, `--err-text`, also on the colour's own tint. White on `--accent` is 3.8:1 in light and 2.7:1 in dark.
- **Radii**: `--r-1`(3) `--r-2`(5) `--r-3`(7) `--r-4`(9) `--r-5`(12). Small. Cards `--r-4`(9), pills 999.
- **Spacing**: 4-base — `--space-1`(4) … `--space-8`(48), plus `--s-1..10`. No raw px gaps.
- **Type**: `--font` (Inter), `--mono` (JetBrains Mono). Sizes `--fs-xs`(11) … `--fs-2xl`(28).
  Weights `--fw-regular/medium/semibold` (400/500/600 — never 700+ for UI text; 700 is reserved for
  the brand mark + tiny uppercase labels).
- **Elevation**: `--shadow-0..4` + `--shadow-window-focused/-unfocused` + `--shadow-inset`. Higher =
  more "lifted" (menus, dialogs, focused window). Don't stack ad-hoc box-shadows.
- **Motion**: `--duration-fast`(80ms) `-base`(160) `-slow`(240); `--ease-standard`, `-emphasized`.
  Hover/press = fast. Open/close = base. Never animate layout-affecting props on a timer.
- **Focus**: `--focus-ring`. Every interactive element shows it on `:focus-visible`. Non-negotiable.

## Components (reuse, don't reinvent)

| Component | Use for | Don't |
|---|---|---|
| `Btn` (Primary/Default/Ghost/Danger × Sm/Md) | Every button | Hand-roll a `<button class>`; raw buttons miss focus ring + states |
| `IconBtn` | Square icon-only action | Put a bare `<Icon>` in a clickable `<span>` |
| `Icon` | All iconography | Inline SVG, emoji, icon fonts |
| `Panel` / `.card` | Titled content block | Nest panels >1 deep |
| `Field` | Label + input + hint wrapper | A naked `<label><input>` |
| `Toggle` | Boolean setting; give it a `Label`, or an `AriaLabel` when the row says it | A checkbox for an on/off *preference* |
| `Dialog` | Modal confirm / form | A window for a yes/no question |
| `Dropdown` | Top-bar flyout (clock, user) | Reuse for in-page selects (use `<select class="prefs-select">`) |
| `ContextMenu` | Right-click menu | A dropdown anchored to the cursor |
| `Badge` / `Chip` / `Grade` | Status pills | Color-only status with no text/icon (a11y) |
| `Toast` (via `ToastService`) | Transient feedback | A dialog for "saved" |
| `Spinner` / `Progress` | Loading / determinate progress | A "Loading…" string |
| `AppFrame` + `WindowManagerService` | **Any new app** = a window | A full-page route; AgentOS.NET apps live in windows |
| `ModelPicker` | Choosing an LLM model (priced, provider-filtered, `Custom…` for aliases) | A `<datalist>` input — it hides every option once the box has a value |
| `AgentMascot` (role × `MascotState`) | Showing *which agent* and *what it is doing* (Workflow nodes, Agent profiles) | Ad-hoc agent emoji/avatars; a mascot as the **only** status signal (keep the text/badge beside it) |

### Living icons

Every `Icon` carries `ic-<name>` and has its **own** micro-animation (gear spins, bell rings, trash
shakes, play nudges, house hops… — all 48, enforced by a unit test). It plays when the enclosing control
is hovered or keyboard-focused, when a toast arrives, or continuously with `<Icon Loop="true">` for a busy
state. Rules: declare a new icon's motion as `--ic-anim` (+ `--ic-origin`) in the "Living icons" block of
`app.css`; animate `transform`/`opacity` only; nothing loops at rest unless `Loop` says so; Dash tiles lift
on hover and squish on press. Same opt-outs as the mascots (`prefers-reduced-motion`, System → Appearance
→ *Animations*).

### Brand mark + loading

`BrandMark` (Shell UI kit) is the AgentOS.NET product icon: a friendly agent face (antenna with a gold light, big
eyes, cheeks, smile) on the accent squircle, in the mascot palette (`--mascot-*`). It is inline SVG with no
ids; the gradient is the wrapper's CSS background. The same mark appears everywhere:

- `wwwroot/favicon.svg`, plus `favicon-32.png` and `apple-touch-icon.png` rendered from it;
- the Keycloak login tile (data-URI twin);
- the sign-in, sign-up and verify pages;
- the About hero;
- the README and the GitHub social preview (`docs/assets/`).

- **States:**
  - **Still at rest:** on hover it blinks and waves its antenna once.
  - **`Busy="true"` (loading):** bobs, glances left and right, and the antenna light pulses. This is its only
    looping state.
- **Loading = the agent at work:** `<Spinner>` renders the busy mark plus three "thinking" dots (small 16 /
  medium 26 / large 44 px). The reconnect screen uses the same character. It loops only while something is
  loading, and is still under reduced motion or Animations off.
- `Decorative="true"` when a visible "AgentOS.NET" label sits next to it (hidden from assistive tech); otherwise it is
  `role="img"` named "AgentOS.NET".

### Agent mascots

One cartoon character per role, defined once in `Components/UI/AgentMascot.razor` + the `.mascot` block
in `app.css`; the gallery of every role × state is on `/_/components`.

- **Roles**: Orchestrator (violet, baton), Requirement (amber, clipboard + pencil), Coding (blue,
  laptop), Testing (green, magnifier), QA (rose, shield stamp); anything else (plugins, custom agents)
  gets the slate antenna bot. An **Evaluator** node is drawn as QA — it runs as the QA agent.
- **States**: idle (still; hops + blinks when you point at it, its node or its row) · running (bob + prop works — the only state that loops) · done (hop, ^^ eyes, sparkles twice) ·
  failed (shake, X eyes, sweat) · canned (asleep, grey, zzz a few times — never the happy look on offline output) ·
  skipped (grey, faded). The face carries the state, so it reads with motion off.
- **Colors**: only `--mascot-*` tokens (illustration palette, identical in both schemes). Props that
  stick out past the body use mid-tones so they read on light **and** dark surfaces.
- **Performance**: nothing loops at rest (a test enforces it — idle loops inside glass windows cost 60 → 20 fps); animate `transform`/`opacity` only; no `filter` on or above animated content (greying
  is a palette swap); no `<defs>`/ids, so any number can share a page.
- **Motion off**: `prefers-reduced-motion`, or System → Appearance → *Animations* (per viewer,
  `<html data-agent-motion="off">`, restored by `theme.js` before Blazor mounts).

### Service status (System → About)

`Components/UI/AboutServices.razor` + the `.about-*` / `.topo-*` block in `app.css`; data from
`Services/About` (one `IServiceProbe` per service behind the cached, single-flight `SystemStatusService`).

- **Layout (GNOME *About* page)**: a centred hero (`.about-hero`: the Orchestrator character, product name,
  version + build, tagline, `.about-chip` links) → a status banner tinted by the overall health
  (`.about-status`) → the SVG service map (`.about-topo`, `role="img"` with an aria-label naming every state)
  → an Adwaita boxed list (`.about-list`) with one native `<details class="about-row">` per service — the
  accessible table alternative. A row shows icon tile, name + one-line summary, version, latency and state;
  expanding it shows the facts (`.about-facts`, label-over-value tiles) and, for platform admins only, an
  *Infrastructure* section (`.about-infra`). Degraded / down rows open by default.
- **States**: `is-healthy` (ok) · `is-degraded` (warn) · `is-down` (err, dashed edge) · `is-off` = *Not in
  this run* (dashed, muted — an absent optional service is not an outage and never counts in the headline).
- **Motion**: none at rest; only the Refresh icon loops while a probe runs.
- **Adding a service**: implement `IServiceProbe` (it may throw — the aggregator turns throws and timeouts
  into Down), register it in `Program.cs`; never show secrets (keys = *Configured / Not set*).

### Desktop shell anatomy (and who owns what)

- **TopBar** (`Components/UI/TopBar.razor`) — GNOME top panel: LEFT = an **Activities** button + the
  active-window title; CENTER = the **clock** (deep-links System → Date & time); RIGHT = theme toggle +
  a GNOME system menu (aggregated network/sound/battery + gateway health dot + avatar → quick settings).
  Dark in both themes. No brand mark, no standalone workspace item.
- **Dash (dock)** (`Taskbar.razor` in `AgentOs.Web.Shell/UI`) — flat translucent GNOME Dash, no Start
  button, no magnify. **Four pinned apps**: Home · Workflow · Board · Settings (hub); Terminal and Files are Board tabs (**Log**, **Files**)
  (the target is five — [docs/plans/ux-simplification.md](../plans/ux-simplification.md)). Running apps
  show a dot; the focused app's dot widens to an accent pill. Unpinned admin/system apps (Users, Evidence,
  API tokens, Data, Audit log, Policy, Prompts, Agent profiles, Plugins, MCP, System) are reached via the
  Settings hub + Activities. Reads `AppCatalog` (respect `AdminOnly`).
- **Activities overview** (`AppShellLayout.razor`, `.ko-overview` — the old `.kickoff` selector) —
  full-screen launcher opened from the top-bar Activities button: a search field, a **virtual-workspace
  thumbnail strip** (each thumb previews its windows as app-colour dots, active outlined white), a
  **window exposé** of the active workspace, **every app the user may open grouped by category**, and
  recents. Search matches apps **and settings** (every Settings page + every setting label,
  `SettingsSearch`), and a settings hit deep-links to its page (`SettingsLinks.Open`). It also lists **actions**
  (`ShellActions`: run the pipeline, add a model key, invite a member, switch theme, sign out). **Ctrl/⌘+K
  opens it from anywhere** (`shell-keys.js`) — except while Workflow is focused, where Ctrl+K stays "Add a node".
- **Virtual workspaces** (`WindowManagerService`: `WorkspaceCount` / `ActiveWorkspace` / `SwitchWorkspace`
  / `WindowsOn`) — N GNOME workspaces. A window belongs to a workspace; `WindowHost` renders only the
  active workspace's windows, and the TopBar title + dock pill reflect it. Switch from the Activities
  thumbnail strip.
- **Windows** (`AppFrame` ← `WindowHost` ← `WindowManagerService`) — one entry per open app; z-order
  on focus; CSD drag/resize/maximize; grab a maximized window's titlebar to restore it under the cursor.
- **Settings hub** (`SettingsHub.razor`, pinned "Settings") — every setting behind **one rail** (GNOME
  Settings style, never a rail inside a rail): a search field, then pages under group headings — **AI**
  (Model keys, Routing, Agent profiles, Prompts, Autopilot) · **Connections** (GitHub, MCP servers, Plugins) ·
  **Governance** (Tool policy, Activity log — changes & sign-in | tool calls) · **People & data** (Users, API tokens, Data) ·
  **Personal** (General, Appearance, Date & time, Notifications, Session) · **System** (About, Diagnostics,
  Platform). Deep-link with `SettingsLinks.Open(WM, "<page>")` (e.g. `keys`; legacy `llm/keys` still
  works) — open or not. Every "you need to configure X" message is a **fix-it button** to the exact page.
- **System app** (`SystemApp.razor`, unpinned standalone) — the Personal pages + About with its own rail
  when launched on its own; inside the hub it renders one `Section` and no rail of its own. (The clock dropdown *deep-links* here via `WM.RequestLaunchTab("system","datetime")`.)

## Rules (the part that keeps it coherent)

1. **New capability = a page in an existing app, a settings group, or an Activities action — not a new
   app.** A new app (registered in `AppCatalog`, rendered in `WindowHost`, `AdminOnly` if needed) is
   only for a *daily primary task*; the old "new feature = new app" rule caused the sprawl
   [ux-simplification.md](../plans/ux-simplification.md) undoes. Never add top-level routes/pages.
2. **Settings live in the Settings hub.** Device/shell preferences go in the **System** category
   (`SystemApp`); admin/governance config goes in its own hub category — never scattered into a
   feature page or a top-bar dropdown. Surfaces may *deep-link* to the right category, but the control
   + persistence live in the hub.
3. **Tokens or nothing.** No raw hex, px spacing, or px radius in a component. If a needed value
   doesn't exist as a token, add the token first.
4. **One accent, color = state.** Blue accent for interactivity/selection; ok/warn/err for state.
   No decorative color. No second brand hue.
5. **Reuse the component vocabulary.** Before writing markup + CSS, check the table above. New
   shared widget → it goes in `Components/UI/` with tokens, not inline in a page.
6. **Icons through `Icon`.** One set, `currentColor`, sized via `Size=`. New glyph → add a case to
   `Icon.razor` + a row to `icon-map.md`.
7. **Every interactive element: keyboard + focus ring + a11y name.** `:focus-visible` shows
   `--focus-ring`; icon-only controls carry `aria-label`/`Title`; status never color-only.
8. **Motion is opt-out-able and non-blocking.** Use the motion tokens; honor
   `prefers-reduced-motion`; never gate an action behind an animation finishing.
9. **Light + dark, both wallpapers.** Test any new surface on `data-theme` light *and* dark, over a
   light *and* a dark wallpaper. Glass surfaces must stay legible on all four.
10. **KC login mirrors the shell.** A token change that affects sign-in chrome
    (accent, font, card, radius) updates `infra/keycloak/themes/agentos/login/` too.

## Adding a screen — the checklist

- [ ] Is it an **app**? Register in `AppCatalog` + `WindowHost`; don't add a route.
- [ ] Reuses `Btn`/`Field`/`Panel`/`Toggle`/`Dialog`/`Icon` — no hand-rolled equivalents.
- [ ] Only `var(--…)` tokens — zero raw hex/px.
- [ ] One accent; state colors only for state.
- [ ] Keyboard-reachable; `:focus-visible` ring on every control; a11y names on icon-only buttons.
- [ ] Legible in light+dark × light+dark wallpaper; glass stays readable.
- [ ] Settings (if any) live in the Settings hub (device prefs → System category), deep-linked — not inline; each is a `SettingDescriptor`, so Activities search finds it.
- [ ] No new app unless it is a daily primary task (Rule 1); expert fields go behind "Advanced".
- [ ] Motion via tokens, `prefers-reduced-motion` respected.

## Known debt (don't widen it)

- Two card primitives exist (`.card` legacy, `.panel` preferred) — prefer `Panel`; don't add new
  `.card` usages.
