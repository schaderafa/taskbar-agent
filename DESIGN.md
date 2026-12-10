---
name: Taskbar Agent
description: Native Windows 10/11 Fluent Dynamic Island and quick-control flyout for parallel AI agents and IDEs.
colors:
  surface-canvas-dark: "#202020"
  surface-subtle-dark: "#191919"
  surface-elevated-dark: "#282828"
  control-rest-dark: "#303030"
  control-hover-dark: "#3B3B3B"
  control-pressed-dark: "#262626"
  border-strong-dark: "#3D3D3D"
  divider-dark: "#303030"
  text-primary-dark: "#F5F5F5"
  text-secondary-dark: "#C2C2C2"
  text-muted-dark: "#999999"
  surface-canvas-light: "#F6F6F6"
  surface-subtle-light: "#EBEBEB"
  surface-elevated-light: "#FFFFFF"
  control-rest-light: "#EEEEEE"
  control-hover-light: "#E3E3E3"
  control-pressed-light: "#D8D8D8"
  border-strong-light: "#D4D4D4"
  divider-light: "#E2E2E2"
  text-primary-light: "#181818"
  text-secondary-light: "#474747"
  text-muted-light: "#606060"
  accent-windows-default: "#60CDFF"
  status-success-dark: "#3BC983"
  status-warning-dark: "#F5B041"
  status-error-dark: "#F26B6B"
  brand-claude: "#D97757"
  brand-gemini: "#669DF6"
  brand-antigravity: "#38BDF8"
  brand-codex: "#818CF8"
  brand-chatgpt: "#19C37D"
typography:
  title:
    fontFamily: "Segoe UI Variable Text, Segoe UI"
    fontSize: "13px"
    fontWeight: 600
    lineHeight: 1.3
  body:
    fontFamily: "Segoe UI Variable Text, Segoe UI"
    fontSize: "12px"
    fontWeight: 400
    lineHeight: 1.38
  label:
    fontFamily: "Segoe UI Variable Text, Segoe UI"
    fontSize: "11.5px"
    fontWeight: 600
    lineHeight: 1.25
  caption:
    fontFamily: "Segoe UI Variable Text, Segoe UI"
    fontSize: "10.5px"
    fontWeight: 400
    lineHeight: 1.25
rounded:
  win10: "0px"
  control: "6px"
  island: "6px"
  flyout: "10px"
  pill: "10px"
spacing:
  xs: "4px"
  sm: "6px"
  md: "10px"
  lg: "14px"
components:
  button-accent:
    backgroundColor: "{colors.accent-windows-default}"
    textColor: "#141414"
    rounded: "{rounded.control}"
    padding: "6px 12px"
  button-flat:
    backgroundColor: "{colors.control-rest-dark}"
    textColor: "{colors.text-primary-dark}"
    rounded: "{rounded.control}"
    padding: "6px 10px"
  button-ghost:
    backgroundColor: "transparent"
    textColor: "{colors.text-secondary-dark}"
    rounded: "{rounded.control}"
    padding: "5px 7px"
  nav-tab-active:
    backgroundColor: "{colors.surface-elevated-dark}"
    textColor: "{colors.text-primary-dark}"
    rounded: "{rounded.control}"
    padding: "5px 8px"
  row-interactive:
    backgroundColor: "transparent"
    textColor: "{colors.text-primary-dark}"
    rounded: "{rounded.control}"
    padding: "9px 10px"
  composer-input:
    backgroundColor: "{colors.surface-elevated-dark}"
    textColor: "{colors.text-primary-dark}"
    rounded: "{rounded.control}"
    padding: "6px 9px"
---

# Design System: Taskbar Agent

## Overview

**Creative North Star: "The Native Taskbar Instrument"**

Taskbar Agent is an Operate-mode Windows desktop instrument that behaves like a first-party extension of the Windows 10 and Windows 11 shell. At rest, the Taskbar Island disappears seamlessly into the taskbar surface—matching the OS theme, accent preference, and corner geometry—so the developer stays in flow. The moment an AI agent begins thinking, requests permission, finishes a turn, or throws an error, the Island elevates with restrained semantic color, a brand-authentic animated mascot, and a single crisp bottom status rail.

Clicking or hovering opens a content-adaptive, keyboard-first Flyout (`368–388` DIP wide, `174–520` DIP tall) structured with layered neutral surfaces, clear visual hierarchy, full interactive states (default, hover, pressed, focus ring, disabled), and non-blocking inline feedback. Every pixel serves immediate task execution: zero dead vertical voids, zero decorative chrome, zero uninstalled tool noise, and 100% consistent PT-BR microcopy.

**Key Characteristics:**
- Native dual-shell fidelity adapting automatically between Windows 11 rounded floating Fluent surfaces (`6px` / `10px` with ambient shell shadow) and Windows 10 flush shadowless sharp geometry (`0px` corners docked directly against the taskbar), across Dark and Light themes.
- 3-tier calm Island lifecycle: compact idle (`136px`), live work / brief completion peek / urgent approval (`242–268px`), and quiet post-peek summary (`154px`, `"1 aviso"`), backed by WCAG 1.4.13 hover-intent & post-dismiss latch.
- Brand-authentic micro-identity via 22 brand profiles / 18 custom vector & pixel mascots (`MascotView`) paired with WCAG AA verified brand text contrast (`ThemeService.EnsureReadableBrandText`).
- Complete keyboard operability (`Ctrl+1/2/3`, `Ctrl+N`, `Ctrl+,`, `Esc`, Tab focus rings) and full-row tactile targets.
- Honest local feedback: non-blocking inline toasts with `Desfazer` undo support, flicker-free in-place chat streaming with `--resume` session continuity, subtle optional sound cues (`SoundService`), and direct error recovery (`Tentar novamente` + `Abrir no terminal`).

## Colors

A restrained, dual-theme Windows Fluent neutral hierarchy where system accent and brand colors are strictly reserved for active selection, live agent identity, and semantic state communication.

### Primary
- **Windows Shell Accent** (`#60CDFF` fallback in Dark; live DWM registry accent at runtime): Primary CTAs, active switches, active project indicator pill, and accessible keyboard focus ring (`FocusRingBrush`).
- **Active Brand Identity** (`BrandCatalog` — e.g., Claude Terracotta `#D97757`, Gemini Blue `#669DF6`, Antigravity Sky `#38BDF8`, Codex Indigo `#818CF8`, ChatGPT Emerald `#19C37D`): Mascot fills, active provider pill border/tint, Island progress rail, and enabled Chat send action.

### Secondary
- **Success Emerald** (`#3BC983` dark / `#0E7A45` light): Running tool indicator dots, connected hook status, completion dot, and success toast borders.
- **Attention Amber** (`#F5B041` dark / `#B45D00` light): Unified `WaitingInput` state across Island surface tint, border, status dot, and bottom indicator pill.
- **Alert Coral** (`#F26B6B` dark / `#C42B1C` light): `Error` states, streaming Stop action, and error toast / chat recovery banners.

### Neutral
- **Dark Surface Ladder**: Recessed chrome (`#191919`), Flyout canvas (`#202020`), Elevated cards/bubbles (`#282828`), Control rest (`#303030`), Control hover (`#3B3B3B`), Control pressed (`#262626`), Hairline divider (`#303030`), Strong border (`#3D3D3D`).
- **Light Surface Ladder**: Recessed chrome (`#EBEBEB`), Flyout canvas (`#F6F6F6`), Elevated cards/bubbles (`#FFFFFF`), Control rest (`#EEEEEE`), Control hover (`#E3E3E3`), Control pressed (`#D8D8D8`), Hairline divider (`#E2E2E2`), Strong border (`#D4D4D4`).
- **WCAG AA Text Ladder**: Dark primary (`#F5F5F5`), secondary (`#C2C2C2`), muted (`#999999`, ≥ 4.7:1 on `#282828`); Light primary (`#181818`), secondary (`#474747`), muted (`#606060`, ≥ 5.5:1 on `#F0F0F0`).

### Named Rules
**The One Semantic Signal Rule.** In attention states (`WaitingInput`, `Error`), the Island border, subtle surface wash, bottom indicator rail, and mascot dot share one coherent semantic color—never clashing brand and status hues at equal saturation.

**The Verified Contrast Rule.** Every brand hue used for foreground text passes through `ThemeService.EnsureReadableBrandText` (target ≥ 4.5:1 against the active surface), and every accent fill computes its foreground via `ThemeService.GetReadableForeground`.

## Typography

**UI Font:** `Segoe UI Variable Text, Segoe UI` (Windows 11) / `Segoe UI` (Windows 10)

**Character:** Single-family native Windows sans-serif tuned for ClearType display rendering (`TextFormattingMode="Display"`), tight Operate-mode hierarchy, and crisp legibility at compact taskbar and flyout scales.

### Hierarchy
- **Title** (`SemiBold 600`, `13px`, line-height `1.3`): Settings header, Chat empty state brand name, No-CLI empty state title.
- **Row Primary** (`SemiBold 600`, `12.5px`, line-height `1.3`): Active session name, Onboarding card title, Chat composer input.
- **Body & Controls** (`Regular 400`, `12px`, line-height `1.38`): Chat messages, project rows, buttons, combo items, setting labels.
- **Section Label & Island Headline** (`SemiBold 600`, `11.5px`, line-height `14px` block): Tool category headings, Island primary line, tab labels.
- **Metadata & Caption** (`Regular 400`, `10.5px–11px`, line-height `13px` block): Island detail line, shortened project paths, timestamps, footer hints, switch subtitles.

### Named Rules
**The Descender Clearance Rule.** Inside the 40px/36px Taskbar Island, two-line typography uses explicit `BlockLineHeight` (`14px` + `13px`) lifted `5px` from the bottom edge so descenders (`g, j, p, q, y`) never touch the `2px` status/shimmer rail.

## Layout

- **Taskbar Island (`IslandWindow`)**: Anchors cleanly to all four monitor edges (`Bottom`, `Top`, `Left`, `Right`) respecting DPI scale, Auto-Hide, Windows 10 Weather/Feeds slot coverage (`CoverWeatherWidget`), and Win11 centered vs left-aligned taskbar layout. Horizontal width morphs smoothly (`220ms` atomic `SetWindowPos`) across 3 tiers: idle compact (`136px`), active/peek/approval (`242–268px`), and post-peek alert summary (`154px`); vertical height adapts between `82px–108px`.
- **Flyout Panel (`FlyoutWindow`)**: Content-adaptive sizing (`368px` standard / `388px` Chat width; height dynamically computed from `174px` empty up to `520px` max monitor clamp) eliminating dead empty voids. Docks flush (`0px` gap, shadowless) on Windows 10 and floats with `4px` gap + subtle shell shadow on Windows 11.
- **4-Band Structural Grid**:
  1. Top bar (`ProjectCombo` with live green dot for open projects + uniform `30×30px` icon trio: Add, Settings with hook indicator dot, Close).
  2. Context bar (recessed segmented 3-tab rail `Avisos` with live unread badge | `Chat` | `Ferramentas`, swapping cleanly into `← Voltar | Configurações | Realinhar` in Settings).
  3. Conditional non-blocking inline Toast slot (dynamically accounted for in adaptive height).
  4. Scrollable view body (`12px` horizontal padding, tight intra-group `4–6px` rhythm, generous `8–10px` inter-section breaks; dedicated recessed composer well at the bottom of `Chat`).

## Elevation & Depth

Taskbar Agent uses **tonal surface layering** inside the Flyout rather than nested shadows, reserving a single soft ambient shadow exclusively for floating Windows 11 window shells and popups (Windows 10 Flyout renders flush and shadowless to match the native Win10 shell).

### Shadow Vocabulary
- **Floating Shell Shadow (Win11)** (`DropShadowEffect`: blur `10px`, depth `2px`, direction `270°`, opacity `0.24`): Applied once on `OuterShell` in Windows 11 mode; removed (`null`, `0px` margin) in Windows 10 flush mode.
- **Dropdown & Context Menu Shadow** (`DropShadowEffect`: blur `12–14px`, depth `3–4px`, direction `270°`, opacity `0.28–0.30`): Applied to `ComboBox` popups and the Island right-click `ContextMenu`.

### Named Rules
**The Flat-Interior Rule.** Cards, list rows, chips, and chat bubbles never carry drop shadows or left vertical accent stripes; hierarchy inside the Flyout is built strictly from the 3-step tonal ladder (`FlyoutSurfaceSubtle` → `FlyoutBg` → `FlyoutElevated`) plus full-perimeter `1px` borders.

## Shapes

- **Adaptive OS Radii**: Windows 11 uses softly rounded corners (`10px` outer shell, `6px` controls/island/cards, `4px` compact badges/menu items, `10px` switch tracks); Windows 10 automatically switches to sharp `0px` shell/island/control corners (`2px` micro-badges) for native flush integration.
- **Uniform Vector Iconography**: All UI icons (`+`, folder, gear, close, back arrow, terminal prompt, trash) are hand-authored crisp WPF `Path` vectors with consistent `1.25–1.45px` rounded strokes—never emoji or mixed icon fonts.

## Components

### Buttons
- **Accent Primary (`AccentButtonStyle`)**: `6px` radius (`0px` Win10), solid Accent/Brand fill with auto-contrasted foreground, `0.9` hover / `0.78` pressed opacity, and clean muted control surface + `TextMutedBrush` foreground when disabled (e.g., empty Chat composer).
- **Standard Flat (`FlatButtonStyle` / `ChipButtonStyle`)**: `FlyoutControlBrush` fill, `1px` `FlyoutBorderBrush`, hover → `FlyoutControlHoverBrush`, pressed → `FlyoutControlPressedBrush`, `1.75px` `FocusRingBrush` keyboard focus ring.
- **Ghost & Header Icon (`GhostButtonStyle` / `HeaderIconButtonStyle`)**: Transparent at rest, uniform `30×30px` top-bar targets (and `≥ 26×26px` WCAG 2.2 dismiss targets), consistent hover/pressed/focus states, explicit `AutomationProperties.Name`.

### Navigation
- **Segmented Tab Rail (`NavTabStyle`)**: Recessed `FlyoutSurfaceSubtleBrush` track (`2.5px` inner padding) holding 3 equal `RadioButton` tabs (`Avisos` with semantic unread pill, `Chat`, `Ferramentas`). Active tab elevates to `FlyoutElevatedBrush` with `1px` `FlyoutBorderBrush` and `SemiBold` weight.
- **Settings Header**: Replaces the segmented rail with `← Voltar`, centered `Configurações` title, and `Realinhar` action so users always know where they are and how to exit.

### Interactive List Rows (`InteractiveRowButtonStyle`)
- Focusable full-width `Button` rows replacing bare click-only borders for Live Alerts/Sessions and Projects. Full keyboard Tab/Enter/Space activation, hover/pressed background shift, focus ring, semantic state pills (`Aprovação!`, `Pensando`, `Concluído`, `Aberto`, `Ativo`), and secondary actions (`Focar`, `✕` dismiss, Explorer folder, unpin with Undo).

### Switches (`SwitchRowCheckBoxStyle`)
- Full-row clickable Fluent toggle rows (`Abrir ao passar o mouse`, `Cobrir Clima / Notícias (Win10)`, `Sons sutis`, `Ocultar em tela cheia`, `Iniciar com o Windows`) where clicking either the label/subtitle or the `36×20px` pill track toggles state, with row-wide hover/pressed feedback and focus ring.

### Inline Toast Banner (`InlineToastBorder`)
- Non-blocking feedback bar below the context header supporting `Success`, `Info`, and `Error` semantic tints, optional action button (`Desfazer`), dismiss `×`, and auto-hide timer (persisting until dismissed on errors), dynamically updating adaptive flyout height.

### Taskbar Dynamic Island (`IslandWindow`)
- Persistent 3-tier taskbar instrument blending seamlessly when idle (`#02` hit-test fill), elevating when active/hovered, morphing width smoothly (`220ms`), displaying animated `MascotView` with corner status/count badge (`!`, `✓`, `2..9+`), two-line `BlockLineHeight` status + elapsed/agent context, dynamic gesture tooltip, `2px` bottom status/shimmer rail, middle-click dismiss, double-click window focus, and a themed right-click quick `ContextMenu`.

## Do's and Don'ts

### Do:
- **Do** enforce WCAG AA contrast (≥ 4.5:1) on every text and brand token in both Dark and Light themes via `ThemeService`.
- **Do** use `InteractiveRowButtonStyle`, `SwitchRowCheckBoxStyle`, and `ThemeFocusVisualStyle` so every action is 100% keyboard-accessible with visible focus.
- **Do** keep UI copy 100% PT-BR, concise, and actionable—naming what failed and offering immediate recovery (`Tentar novamente`, `Desfazer`, `Abrir no terminal`).
- **Do** update streaming chat responses in-place without clearing `ChatMessagesPanel`, preserving selection and scroll position.
- **Do** keep onboarding optional and 1-click dismissible (`OnboardingDismissed`) while surfacing real value (`Conectar hooks`, `Testar na Ilha`).

### Don't:
- **Don't** display uninstalled CLIs, apps, or IDEs as grayed-out placeholders—show strictly what is installed or open locally.
- **Don't** discard service return tuples (`InstallHook`, `UninstallHook`, `LaunchTool`) silently; every failure must surface via `ShowToast`.
- **Don't** rely on color alone to communicate status—always pair color with explicit text labels (`Trabalhando`, `Aguardando`, `Conectado`, `Desconectado`) and shape/iconography.
- **Don't** attach `MouseLeftButtonUp` to non-focusable `Border` elements for interactive rows, or separate switch labels from their clickable `CheckBox` hitbox.
- **Don't** use emoji/unicode symbols in place of drawn vector `Path` icons or add decorative glass/shadows inside the Flyout interior.
