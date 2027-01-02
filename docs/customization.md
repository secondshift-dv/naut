# Customization

Naut separates collection data from presentation choices. You can change how Home, Gallery, Cards, and Profiles look without changing the underlying media.

## Appearance

**Settings → Appearance** is where users select the installed Theme, Typography and Control Style. Appearance groups controls into Presets, Visual style, Navigation and Buttons. Naut provides three curated primary themes (Obsidian, Logbook, Foundry) and three distinct built-in Control Styles. **Settings → Presentation** opens on **Packs / Advanced** for pack installation and management. The other tabs list individual presentation resources.

Use the contextual **Customize** action on Home, Gallery, Cards or Profiles to apply layout, frame, backdrop and effect choices to the relevant surface. The built-in Home, Spotlight, Profile, Card, Media and Gallery categories each offer three curated alternatives. Saved legacy selections resolve through compatibility mappings; installed-pack selections remain independent when their definitions are available.

Naut 0.1.3 supports **Presentation Contracts 6 and 7**. Appearance opens on Presets. A single pack can offer several named Global Presets. Selecting one updates inherited cards and layouts while preserving explicit Profile choices. To keep Editorial on a specific Profile, choose it in Customize. The built-in defaults are Journey on Home, Pinboard in Gallery and Identity for Profile cards. To balance portrait and landscape cards, select Wall in Gallery Customize. Saved individual choices remain available.

Open Insights to customize its layout, backdrop, podium, leaderboard, charts and effect. Compatible palettes in Appearance can set a theme, Insights backdrop and chart together. Update official packs from Settings or [convert a copy of your private pack](development/presentation-packs.md#converting-a-private-pack).

Packs can provide layered Gallery scenes, responsive navigation and coordinated Global Presets in Appearance. Compatible installed collections can be applied as a single transaction; individual components remain separately selectable. Explicit Profile choices retain priority. Home and Profile support multiple Banner slots with bounded playback. Compatible packs using Naut v0.0.40 can also compose immersive Home stages, paper-style Profiles, fixed Gallery slots, independent Card hover canvases, live media overlays, and themed Import and Inspector surfaces. Naut v0.0.41 adds a looping Favorites reel, compact breadcrumb navigation switch, local native button styling, flexible Profile Banner geometry, bounded section-header and rating/Favorite icon styling, Media Card control icons, translucent paper panels and Card text outlines. These options are pack-defined; existing components retain their appearance when the options are omitted. Naut v0.0.42 adds independently configurable Paper palette colors, full-viewport Home backdrops, optional Maintain composition for modular Profiles, independent Gallery effects, numbered Banner slots and separate Banner media and scene effect controls. Custom navigation can overlay Home, Gallery and Profile independently. Naut v0.0.43 adds pack-defined Media Grid and Editorial row justification and optional decorative hearts for Live Overlay, without changing the functional Favorite control. Banner framing uses each slot's video or poster independently, including when Reduced Motion is active. In short windows the preview scrolls with the editor so all controls remain reachable.

Compatible packs can independently style Profile identity, shaped or alpha-masked media, Cover and Banner apertures, Figure size and toolbar visibility, Media Card artwork, local dropdowns and pagination, Profile Tools, and bounded scene decoration. These options are opt-in; earlier pack contracts remain supported. Hidden Profile Tools retain their actions in the overflow menu. See [Presentation Packs](development/presentation-packs.md) for authoring fields.

## Navigation

Open **Settings > Appearance > Navigation** to select Native or Custom mode, set Navigator and Breadcrumb visibility (Visible, Auto-hide or Hidden), and show or hide the Navigator switch independently. F10 reveals hidden chrome; Esc toggles temporary visibility; Ctrl + , opens Settings directly. Compatible Contract 6 packs can opt Import and Settings into docked or overlay Custom navigation; these protected routes keep navigation visible and reserve space for native controls. Dialogs and editors have priority over recovery shortcuts.

Open **Settings > Appearance > Buttons** to control visibility globally, by surface, or by active layout pack. Gallery Card follows the active Gallery layout pack. Default inherits the global surface setting; the global master takes precedence. Right-click, Shift+F10 or the Menu key still opens contextual actions when buttons are hidden. Customize also offers in-session Undo, Redo, Before/After comparison, and compact or wide preview bounds.

## Select from pack

Open **Customize Home** or **Customize Profile**, choose **Select from pack**, and search your installed packs in the inspector. One selection previews the pack's available components for that editor.

- **Home** fills Layout, Spotlight Layout, Backdrop and Effect.
- **Profile** fills Profile Layout, Media Layout, Backdrop, Profile Effect, Frame, Banner Effect, Card Layout and Card Effect for the Profile being edited.

Naut uses the first compatible definition for each slot. A missing slot keeps its current selection. Try another pack or edit any component individually before choosing **Save Changes**. **Cancel** returns to the saved appearance. Gallery has its own layout and surface effect pickers, and each of its cards follows its Profile's Card choices.

## Home and Gallery

Home and Gallery have their own layout and presentation controls. Gallery arrangement does not replace a Profile's own Card design.

## Profile

Profile customization can control:

- Cover and Banner selection and framing;
- Frame;
- Profile and media layouts;
- Backdrop;
- Profile effects;
- optional 3D Figure selection.

Cover/Banner framing uses the live preview. Changes remain preview state until they are saved. In v0.0.9, the Profile Banner Collection keeps additional alternatives; **Add as Banner** prepares another eligible video while **Save/Cancel** applies or discards presentation selection. Built-in Film, Glitter and Shimmer effects are composited at display time with per-Profile intensity, without changing the original video. Banner effect buttons mark the active choice; moving Film/Glitter/Shimmer layers are more visible, with static reduced-motion fallbacks. Home and Profile use floating Bubbles instead of Aurora, while saved Aurora selections resolve to Bubbles.

## Presentation resources

Naut ships built-in frames, backdrops, effects, typography, and layouts. Advanced users can install declarative Presentation Packs. Technical pack authoring belongs in the [Presentation Pack reference](development/presentation-packs.md).

## Motion and performance

Effects and animated presentation are bounded by Naut's renderer and reduced or suspended when appropriate. Presentation Packs are data/art definitions; they do not execute arbitrary scripts or shaders.

## Optional curated packs

[Browse and download the collection](../packs/README.md), [install a pack](pack-collection.md), or [contribute your own](contributing-packs.md).
