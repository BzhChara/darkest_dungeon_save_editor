# Native C# DSON codec migration

All desktop reads and writes use `DsonSaveCodec.CreateNative()`. A window
shares its C# codec across catalog loading, synchronization, map reads,
previews and commits.

## Change from previous builds

The Java reference mode and its launcher have been removed. The editor
ignores old `--codec` arguments and starts normally with the built-in codec.
No settings or save files need conversion.

## Regular release

`tools/Publish-Release.ps1` builds a self-contained Windows x64 package.
Run `DarkestDungeonSaveEditor.App.exe` directly from the extracted folder.

## Desktop test build

Run `tools/Build-NativeCodecTest.ps1` from PowerShell 7 on Windows. It publishes
into a new `artifacts/native-desktop-builds/<run>/` directory without replacing an
existing package. This local package requires the installed .NET 8 Desktop Runtime.
Open `DarkestDungeonSaveEditor.App.exe`. The title includes **C# test build**
when built with `-p:NativeCodecTestBuild=true`. Both packages use the same codec.

The test build retains the normal profile selector and write guards. Test on
copies first; selecting an original profile can write that original when an edit
is explicitly applied. Automated corpus regression copies the inputs and treats
every original as read-only. Live-game tests require a separately authorized
test profile.

## Validation coverage

The supplied issue #3 save and local sample copies passed native decode,
edit, encode and readback checks. Unchanged saves were byte-exact. The
codec also preserves unsupported fields as opaque bytes.

On 2026-10-13, a dedicated modded test profile passed in-game loading, town gold,
trinket and stagecoach hero generation, raid inventory edits, chest placement
and interaction, party movement, return-to-town entry and editor synchronization.
The user manually confirmed recruitment, trinket equipping and subsequent
save/reload. These results cover the tested samples and actions, not every Mod
or save layout. The issue reporter's own in-game environment still needs
separate validation.

## Attribution

Binary layout, the 53-based UTF-8 name hash and known field-type paths derive
from [robojumper/DarkestDungeonSaveEditor v0.0.70](https://github.com/robojumper/DarkestDungeonSaveEditor/tree/13fa97a28b9f405a85d93ba05fc9bad269b3c7da).
Copyright (c) 2018 robojumper. The full MIT notice is retained beside the C# source
in `src/DarkestDungeonSaveEditor.Core/Dson/LICENSE`. Application builds and
release packages include a copy at `licenses/Dson/LICENSE`.
The editor's GPL-3.0-or-later license does not remove the original MIT notice.

## Preservation and compatibility

- The original binary passed to `EncodeAsync` is the preservation source. An
  unchanged JSON view returns exactly its original bytes. Without an original,
  the codec builds a new document using known field paths and supported types.
- JSON names and values use `System.Text.Json` escaping. Literal `###` text stays
  a string. Native hashes are represented as integer values, not a string shortcut.
- An edited document retains native field order, every duplicate occurrence,
  untouched value bytes, embedded documents, revision and reserved header/field
  bits. Offsets and hierarchy counts are rebuilt. Alignment padding is retained
  where the required padding length is unchanged.
- The existing editor needs unique JSON keys. Its view exposes the first native
  occurrence of each name. Unrelated edits preserve all occurrences; changing or
  removing an exposed duplicate field is rejected because the target occurrence
  is ambiguous. Deleting an enclosing object removes that whole subtree.
- Unrecognized payloads (including unsupported nonfinite values or invalid UTF-8
  text) have an opaque JSON marker. Unchanged opaque bytes are preserved. Editing
  opaque data, copying its marker to a new field without native metadata, or
  relocating it to an alignment that cannot be established, fails.
- Known floats accept integer-spelled JSON numbers and reject overflow. Native
  characters require one ASCII character; names are limited to 510 UTF-8 bytes.
  Unknown float/array field types require additional verified format knowledge.
- Structural checks reject inconsistent section lengths, overlapping field
  offsets, incorrect name hashes and object relationships. Nesting is bounded.
  The supported layout has contiguous metadata sections and no unreferenced DATA
  prefix. Extended header bytes are retained when the recorded header size and
  metadata offset agree.
- Conversion occurs before output publication. A uniquely named temporary file
  is moved into place only after successful conversion and a cancellation check.
  Input/original paths cannot be used as binary conversion output paths.

JSON equality alone cannot prove that a decoder preserved native information.
Regression checks therefore include independent binary fixtures, direct payload
and metadata inspection, and byte-exact no-op comparisons with original saves.

## Validation commands

From the repository root:

```powershell
dotnet build DarkestDungeonSaveEditor.sln -c Release -m:1
dotnet run --project tests/DarkestDungeonSaveEditor.ContractTests -c Release --no-build -- . --native-codec
dotnet run --project tests/DarkestDungeonSaveEditor.ContractTests -c Release --no-build -- . --native-all
dotnet run --project tests/DarkestDungeonSaveEditor.ContractTests -c Release --no-build -- . --native-upload-regression '.research/github issues/#3'
dotnet run --project tests/DarkestDungeonSaveEditor.ContractTests -c Release --no-build -- . --native-desktop
dotnet run --project tests/DarkestDungeonSaveEditor.ContractTests -c Release --no-build -- . --native-save-regression path/to/corpus.json
```

The upload runner hashes the supplied files, copies them into an isolated
artifact directory and rechecks the originals after the run. It checks current
and backup profiles for byte-exact unchanged output. It also appends a
test-only scalar, checks the edited JSON view and verifies that the original
DATA and field metadata remain intact. Never install these outputs in the game.

The full native suite covers application edit/preview/commit guards and map,
inventory, hero and encounter workflows using synthetic workspaces. None of
these checks substitutes for loading edited saves in the actual game.

The desktop group runs the compiled WPF handlers in a hidden window and
verifies localized titles, shared codec instances, quantity previews, guarded
commits, verified backups and post-commit refresh. It also checks initial-sync
failure, retry, closing and cancellation. Confirmation dialogs are not automated.

The corpus manifest lists `sources`, each with a unique simple `name` and an
absolute `directory`. The runner hashes all input files, copies JSON-named saves
to a unique artifact directory, and rechecks all originals after testing. It
covers binary and plain JSON saves, backups and nested expeditions. In addition
to no-op byte comparisons and an append preserving every original DATA span,
it edits an existing scalar in each supported binary file. Decode errors or
mismatches fail the regression. Unknown fields remain opaque and unchanged.

Optional `workflows` entries identify a `source` and relative `profile` path.
With `gameDirectory` and optional `workshopDirectory`, these exercise the real
quantity catalog, preview, guarded commit, backup and refresh on a second profile
copy. Installed content is read only; Mod manifest generation is not invoked.
The synthetic edits and copied profiles are regression artifacts, not saves
intended for installation in the game.
