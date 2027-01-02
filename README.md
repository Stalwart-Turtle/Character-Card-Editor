# CardWork

A Windows desktop editor for AI roleplay **character cards** — the PNG files with
embedded JSON used by SillyTavern, Agnai, Risu and other frontends.

Built with **.NET 8 / WPF** and [AvalonEdit](https://github.com/icsharpcode/AvalonEdit).

The UI uses a **Midnight Lavender** dark theme: background `#11131B`, sidebar and
status bar `#191C27`, panels `#202430`, borders `#34394A`, primary text `#E8EAF4`,
accent `#B5A5FF` (selection highlight, active toggles). Scrollbars, tooltips,
menu popups and the native caption bar are themed to match (thin dark scrollbars,
dark tooltip boxes, dark webkit scrollbars inside the HTML previews). Save-state colours stay
as approved: green `#90EE90` in sync, yellow `#FFD700` uncommitted edits.

## What it does

- **Loads** character cards from PNG (with `chara` / `ccv3` tEXt chunks),
  CHARX (`.charx` zip) and plain `.json` files.
- **Creates** minimal character cards: File → *New Character Card…* walks you
  through version (v2 or v3), card name, any plain PNG image (no card data
  needed — it's just the avatar) and a save location;
  the card then exists with only the name filled and everything else empty,
  and opens in Edit mode ready to fill in. Every step is cancellable.
- **Detects the spec automatically** — `chara_card_v2` (v2) or `chara_card_v3` (v3)
  — by the `spec` field, never by guessing from fields.
- **Edits every field** through buttons down the left side: Raw JSON, Name
  (with a rename dialog), Nickname, Description, Personality, Scenario,
  First Message, Alternate Greetings (with an Up/Down greeting navigator plus
  Add Greeting / Delete this Greeting buttons — deletes renumber the list
  automatically — and a Reorder Greetings view: drag rows into a new order,
  Reset Order restores the order the view opened with, and nothing touches the
  card until Save New Order; the saved reorder is a single Ctrl+Z/Ctrl+Y. Rows
  carry their original slot number so you can see where greeting #7 landed, a
  thin separator marks every 10th position, and the hover tooltip is capped to
  a small box with just enough text to remind you of the content),
  Group-Only Greetings, Example Dialogue, Creator Notes,
  System Prompt,
  Post-History Instructions, Tags, Creator, Character Version, Lorebook,
  Extensions, and — last — the three provenance fields (Source, creation_date,
  modification_date). Those open in a read-only **View** mode by default: the
  info bar explains they hold provenance metadata and are not meant to be
  edited by users, and an explicit **Edit** button unlocks the pane
  ("Edit this field at your own risk").
- **Info bar** above the editor explains each field and shows character/token
  estimates so you can see what costs prompt space.
- **Extraction mode** (Card menu): swaps the field buttons for extraction
  views. **Message Media Extraction** scans the First Message and every
  Alternate Greeting; **Creator's Notes Media Extraction** scans the
  Creator's Notes field (often HTML with linked media). Both look for linked
  media (markdown images, `<img>` tags, and links to image/video/audio
  files) and show a read-only gallery: square letterboxed tiles (3 per row
  at default window size, more when wider), animated images animate, videos
  show their first frame with a play overlay, audio shows a music note.
  Message items are numbered `01-01`, `01-02`, `02-01`, …; Creator's Notes
  items `CN-01`, `CN-02`, … Cards without linked media show a plain
  *No media found* note.
  An info bar above the gallery explains the mode and hosts **Batch
  Save**: a Save-As-style dialog that asks for a destination folder and a
  file *prefix* (not a file name), then downloads every scanned item at
  original resolution as `(prefix)-(designation).<ext>` — e.g.
  `Hunt-01-01.png` for messages or `Hunt-CN-01.png` for Creator's Notes.
  Extensions are detected from file magic bytes, then Content-Type, then the
  URL. Per-item saving also works via the gallery's right-click menus
  (save image / copy).
- **Localize this card** (third button in Extraction mode, set apart by a
  gap): saves every linked media file into a subfolder of your SillyTavern
  `public` directory and rewrites the card's media links to root-relative
  local paths (`/img/cardassets/<card>/<file>`), so the card keeps working
  when remote image hosts die. Requires an ST location (offers to set one),
  then asks **In Place** (rewrites the links and immediately saves over the
  original card file), **Export** (saves a localized copy to a new file,
  leaving the loaded card untouched) or Cancel. Local links resolve in the
  editor's Display and Creator Notes HTML views through a virtual host mapped
  to ST's `public` directory. The destination folder must be inside
  `\public` (new folders can be created; picking elsewhere shows an *Invalid
  Folder* prompt), and you choose a file prefix — files are saved with the
  same `(prefix)-(designation).<ext>` naming used by Batch Save. Only media
  links that were actually saved are rewritten; surrounding markdown/HTML
  and any other links stay untouched. Note: an open SillyTavern page keeps
  card data in memory and only re-fetches at page load — so whenever a save
  lands inside the ST working directory (Save over the original, or Localize
  in Place), the app shows a popup reminding you to reload the ST browser
  window to reflect the new data.
- **Selection mode** (Card menu): a full-area card browser. *Set Card
  Directory* browses any folder; *ST Working Directory* jumps to your
  SillyTavern character cache (`data\<user>\characters` — offers to set the
  ST location first, asks which user folder when there are several, and
  remembers the choice until the ST location is removed). The folder is
  scanned with a fast header walk (PNGs carrying a `chara`/`ccv3` chunk,
  `.charx` and card `.json` files), so a cache of 1,100+ cards lists in
  under a second. Cards render as uniform 2:3 letterboxed tiles — six per
  row at the default window size, more when wider or maximized. The app
  launches straight into Selection mode (a card passed on the command line
  still opens directly in Edit mode). Cards carrying uncommitted pending
  edits get a yellow border around their tile, so work-in-progress cards are
  obvious at a glance. A *Pending Changes Cards* button below the search bar
  filters the gallery to only those cards (click again to show all); the
  filtered view updates on the save/revert/discard event itself, shows
  "All cards with pending changes" in green at the bottom right, turns off
  automatically when a different folder is picked, and shows
  "No Character Cards found" when nothing is pending. The filter is
  app-wide, not scoped to the browsed folder: it lists every card with a
  stored pending edit in any directory (thumbnails for out-of-folder cards
  ride their own virtual-host mapping), including the open card's live
  uncommitted edits before their first flush. Sort and Search apply to this
  list too — search runs the same fuzzy engine against search records built
  from each stored card's JSON, so content matches (not just names) work
  across directories.
  The bottom bar holds a per-page dropdown (50/100/150/200) and a
  ▲ Page X / Y ▼ navigator. Double-click a card to open it in Edit mode;
  right-click offers *Edit* or *Extract Media* (opens the card and switches
  straight to Extraction mode). The top bar carries a **Sort** dropdown
  (A-Z, Z-A, Newest, Oldest — by card name or by import date, using the
  same rule SillyTavern sorts on: the card's `create_date` when present,
  otherwise the file's creation time; Oldest is exactly Newest inverted,
  the last choice is remembered) and a **Search** box that filters the folder the way
  SillyTavern's character search does with fuzzy search enabled: the same
  Fuse.js engine (vendored, Apache-2.0) with SillyTavern's exact
  configuration, scoring each card's name, description, example dialogue,
  scenario, personality, first message, creator notes, creator, tags and
  greetings — so the same query returns the same cards, in the same
  relevance order, as your SillyTavern install, and the bottom bar shows
  "N results | M Cards Hidden". While the index is being built (a second
  or two after a scan) the box falls back to SillyTavern's default
  case- and accent-insensitive name match. Sorting is suspended while a
  search is active and returns when the box is emptied or *Clear Search*
  is pressed.
- **Rendered previews** (read-only) in the info bar toggle:
  - *First Message / Alternate Greetings / Group-Only Greetings* get an
    **Edit / Display** toggle. Display renders the message the way
    SillyTavern does — macros substituted (`{{char}}`, `{{user}}`, the spec's
    curly-brace set), markdown converted by the same Showdown build and
    options SillyTavern uses (vendored `showdown.min.js` 2.1.0, MIT), plus
    SillyTavern's underscore-italic extension so `_text_` renders as
    *text* just like in ST, embedded images (`data:` URIs and URLs) shown,
    ST-style dark chat styling.
  - *Creator Notes* gets a **Plain Text / HTML** toggle that renders the
    field's HTML in the same engine (graphics and CSS animations included).
  - Both fall back to a simplified read-only view if the WebView2 Evergreen
    runtime is missing, and say so in the status bar.
- **SillyTavern location & localized cards** (File menu → *Set ST Location…* /
  *Remove ST Location*): cards that link media from your own SillyTavern
  install (`/img/...`, `img/...`, `\img\...` links in First Message or
  greetings) can be shown with their real artwork. Set the install folder
  (validated: `Start.bat`, `start.sh` and `public\` must be present); the
  choice is remembered in `%APPDATA%\CharacterCardEditor\settings.json`.
  Opening a localized card while no location is set offers to set one (with
  a warning that media stays broken in Display view otherwise). Local links
  are served to the preview panes through a WebView2 virtual-host mapping of
  `<ST>\public`, and Batch Save copies local items straight off disk.
  Removing the location forgets it and breaks localized media again.
- **PNG preview** (top-left) with the spec version label underneath.
- **Find | Replace** (Ctrl+F, Ctrl+H): a Firefox-style bar docked at the
  bottom of the edit pane (it pushes the content up, never overlays). Find
  box with ▲/▼ navigation (wrap-around, matches centered in the view),
  Highlight All (lavender markers over every occurrence, live-updating) and
  Match Case checkboxes; Replace-with box with Replace and Replace All. A
  single Replace acts on the occurrence you are currently browsing (▲/▼ or
  click), then jumps to the next; Replace All is one undo unit. The replace
  controls grey out whenever the pane is not editable text (Display/HTML
  views, the reorder list, the Name field, guarded fields in View mode).
  Full Undo/Redo/Cut/Copy/Paste/Select All as well.
- **Convert** between v2 and v3. Converting v3→v2 stashes v3-only fields under
  `data.extensions.ccv3` instead of destroying them; saving a v3 card as PNG
  additionally writes a `chara` backfill chunk so v2-only frontends can read it.
  The backfill is a clean v2 envelope (spec/spec_version/data only) — hybrid
  cards' v1-era top-level duplicates are dropped from it, so ST never compares
  two disagreeing layers and prints 'Spec v2 data mismatch' warnings.
  Every save also re-syncs hybrid cards' v1-era top-level mirrors from
  `data{}` (the layer every consumer treats as authoritative), so any
  card the app wrote stays mismatch-free for SillyTavern's v2 loader. Saves
  also fill spec-mandatory text fields (scenario, mes_example, …) that sloppy
  cards omit entirely — SillyTavern logs 'data missing' warnings for absent
  keys; an empty string is fine, an absent key is not.
- **Nothing is written until you Save** (Ctrl+S). Edits live in a working copy
  that keeps every field and the Raw JSON view in agreement; **Edit → Revert
  field edit** restores the current field to its value at load time (undoable
  with Ctrl+Z), and **Edit → Revert Card** reverts the whole card to its loaded
  state and erases the edit history (asks for confirmation). Save first
  validates the card (broken structure blocks the write) and asks for
  confirmation before overwriting the file that was loaded. **Export As…**
  (Ctrl+Shift+S) writes a new file without touching the loaded card, and can
  re-target the format (PNG ↔ CHARX ↔ JSON). **Export JSON as…** does the same
  for plain JSON only — the format every card frontend also accepts without a
  PNG — with the same validation gate as Save.
- **Uncommitted edits survive restarts.** While a card has uncommitted edits,
  the working copy — including text still sitting in the edit pane — is stored
  as a *pending edit* keyed to the card's file path, one JSON file per card
  under `%APPDATA%\CharacterCardEditor\pending\` (an older single-file
  `pending.json` is migrated automatically): on close (File → Exit or the
  window ✕), from the crash handlers, every 10 seconds while dirty, and —
  since every commit lands the working copy — on any shift of field, card,
  rename, or greeting, so moving quickly between cards never races the
  autosave. Reopening the card restores those
  edits; several cards can hold pending edits at once. The status bar (the
  card name and spec live in the left column next to the preview) then shows
  only the save state, colored: green *App version in sync with file on disk*,
  or yellow *App version has uncommitted edits - Save card to commit changes,
  or Revert Card to start fresh with the original data*.
  A pending copy is discarded by **Save** (in place) or **Revert Card**. The
  store is a write-behind mirror and the in-memory state is the truth: when
  the open card's state is clean (for instance after undoing a stray
  keystroke), any stored entry for it is stale and is dropped automatically,
  so the yellow tile borders and the Pending Changes list can never contradict
  the status bar.
  **Edit → Discard ALL pending edits** wipes every stored working copy at
  once: a Yes/Cancel confirmation states how many cards are affected, and the
  open card is reverted to its load-time state too so the discarded edits can't
  be re-flushed. Not recoverable. Working copies stored before the store
  recorded source paths (legacy entries) appear as inert '?' placeholder tiles
  captioned with the card name, so the gallery always shows exactly what
  Discard ALL will wipe; they cannot be opened and are removed by Discard ALL.
- Unknown PNG chunks and all `extensions` data survive every round-trip.

## Build & run

```powershell
cd src/CharacterCardEditor
dotnet run            # debug
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

Requires the .NET 8 SDK. The published exe runs on any Windows 10/11 machine
with the .NET 8 Desktop Runtime (or self-contained).

## Usage

`CharacterCardEditor.exe [path\to\card.png]`

Or File → Open (Ctrl+O). Drag-and-drop and file associations are on the roadmap.

**File → Recent** keeps the 5 most recently opened cards (click one to open
it); *Clear Recent History* empties the list. It is stored in
`%APPDATA%\CharacterCardEditor\settings.json` alongside the ST location.

## Specs implemented

- [Character Card Spec v2](https://github.com/malfoyslastname/character-card-spec-v2) — TavernCardV2
- [Character Card Spec v3](https://github.com/kwaroran/character-card-spec-v3) — CharacterCardV3,
  Lorebook, `@@` decorators, CHARX containers

## Third-party components

- `src/CharacterCardEditor/Assets/showdown.min.js` — Showdown 2.1.0 (MIT),
  vendored from a SillyTavern installation so message previews match
  SillyTavern's rendering exactly. License: `Assets/showdown-LICENSE.txt`.
- `src/CharacterCardEditor/Assets/purify.min.js` — DOMPurify (MPL-2.0),
  vendored from a SillyTavern installation; the Display pipeline sanitizes
  rendered HTML with it exactly as SillyTavern does, including the
  `\ufffe` quote-shielding and the `unhashHTMLSpans` patch so raw HTML in
  messages passes through unchanged. License:
  `Assets/dompurify-LICENSE.txt`.
- AvalonEdit (MIT) and Microsoft.Web.WebView2 (MIT) via NuGet.

## Notes / known limits

- Creator Notes can be viewed as fully rendered HTML (graphics, CSS
  animations) via WebView2/Edge; if the WebView2 Evergreen runtime is not
  installed the app falls back to a simplified read-only render and says so
  in the status bar.
- The lorebook is edited as raw JSON (structure-validated on Revalidate).
- Decorators (`@@depth` etc.) are preserved verbatim; the editor does not
  interpret them.
- CHARX embedded assets (`embeded://` URIs, `chara-ext-asset_:` PNG chunks)
  are preserved on save but not editable in this version.