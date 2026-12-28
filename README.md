# Character Card Editor

A Windows desktop editor for AI roleplay **character cards** — the PNG files with
embedded JSON used by SillyTavern, Agnai, Risu and other frontends.

Built with **.NET 8 / WPF** and [AvalonEdit](https://github.com/icsharpcode/AvalonEdit).

## What it does

- **Loads** character cards from PNG (with `chara` / `ccv3` tEXt chunks),
  CHARX (`.charx` zip) and plain `.json` files.
- **Detects the spec automatically** — `chara_card_v2` (v2) or `chara_card_v3` (v3)
  — by the `spec` field, never by guessing from fields.
- **Edits every field** through buttons down the left side: Raw JSON, Name
  (with a rename dialog), Nickname, Description, Personality, Scenario,
  First Message, Alternate Greetings (with an Up/Down greeting navigator),
  Group-Only Greetings, Example Dialogue, Creator Notes, System Prompt,
  Post-History Instructions, Tags, Creator, Character Version, Source,
  Lorebook, dates, Extensions, and more.
- **Info bar** above the editor explains each field and shows character/token
  estimates so you can see what costs prompt space.
- **PNG preview** (top-left) with the spec version label underneath.
- **Find / Replace / Replace All** (Ctrl+F, Ctrl+H) in the editing pane,
  plus full Undo/Redo/Cut/Copy/Paste/Select All.
- **Convert** between v2 and v3. Converting v3→v2 stashes v3-only fields under
  `data.extensions.ccv3` instead of destroying them; saving a v3 card as PNG
  additionally writes a `chara` backfill chunk so v2-only frontends can read it.
- **Nothing is written until you Save** (Ctrl+S) or **Export As…** (Ctrl+Shift+S),
  which can re-target the format (PNG ↔ CHARX ↔ JSON).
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

## Specs implemented

- [Character Card Spec v2](https://github.com/malfoyslastname/character-card-spec-v2) — TavernCardV2
- [Character Card Spec v3](https://github.com/kwaroran/character-card-spec-v3) — CharacterCardV3,
  Lorebook, `@@` decorators, CHARX containers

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