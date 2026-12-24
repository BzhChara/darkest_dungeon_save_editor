# Darkest Dungeon Save Editor

Edit a Darkest Dungeon save on Windows, whether your party is in town or halfway through an expedition. You can restock a backpack, change a hero's quirks, pick a town event or edit the dungeon map. The editor reads the base game and the DLC and Mods enabled in your save.

**[Download for Windows x64](https://github.com/BzhChara/darkest_dungeon_save_editor/releases)** · [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3807749028) · [What's new in v1.0.0](docs/releases/v1.0.0.md)

## Download and run

You'll need Windows 10 or 11 (x64), a local copy of Darkest Dungeon and an existing save. The download includes the .NET 8 runtime.

1. On GitHub, open the **Latest** release and download the ZIP ending in `-win-x64.zip`. The **Source code** archives are for building the editor yourself.
2. Extract the entire ZIP to a writable folder. Run `DarkestDungeonSaveEditor.App.exe`. Keep the other files and folders alongside it.
3. **Close the game and keep a separate copy of your save before loading it.** Steam Cloud can overwrite local edits. You can turn it off in the game's Steam properties under **General**.
4. Click **Discover** to find your Steam installation and saves. Check the account and `profile_*` folder before clicking **Load save**. For other installations, enter the paths manually.

If you subscribed on Steam, run the EXE in `steamapps/workshop/content/262060/3807749028/editor` in the game's Steam library. Leave the editor unchecked in the in-game Mod list.

The **Language** menu switches between English, Simplified Chinese and the system language. You can search for game content in either language.

See the [installation guide](docs/release-installation.md) for folder examples, ZIP verification, updates and recovery.

## What you can edit

| Tab | Where | Actions |
| --- | --- | --- |
| Estate Items | Town | Set amounts of gold, heirlooms, blood, invitations and other resources. |
| Raid Items | Expedition | Change the quantities of provisions, loot and quest items in the party's pack. |
| Trinkets | Both | Search for trinkets and add copies to storage. |
| Events | Town | Add, repeat or replace a town event without advancing the week. |
| Stagecoach | Town | Generate recruits with a chosen level and starting quirks. |
| Heroes | Both | Edit a recruited hero's quirks, diseases, stats and resistances. |
| Quest Board | Town | Create, replace or delete quests. |
| Battle | Expedition | Move the party, edit encounters and objects, or finish a supported quest. |

The first and last tabs change with your save. If you see **Raid Items** and **Battle**, your party is on an expedition.

### Items, trinkets and multiple selections

**Target amount** sets the final quantity of each selected item. If you have two torches and enter `5`, you end up with five. In the backpack, `0` removes every stack of that item and frees up the slots. In town, it sets the amount to zero. The editor checks stack sizes and available backpack slots.

**Amount to add** gives you extra copies of each selected trinket. If you have two in storage, entering `1` brings the total to three. Equipped copies aren't counted in storage. You need enough free slots for the whole batch. You can exceed a trinket's ownership limit after a warning, but the game may stop awarding it.

In the item, trinket and Stagecoach lists, Ctrl+click toggles a row and Shift+click selects a range. Ctrl+Shift+click adds a range. With the list focused, Ctrl+A selects the filtered results and Esc clears your selection.

**Filtering keeps earlier selections, even when you can't see them.** Check the count and review the whole batch before applying it. If one selection fails validation, nothing in the batch is written.

### Recruiting and editing heroes

Use **Stagecoach** to create one candidate per selected class. They share the level and initial quirks you choose. Leave the quirk list empty to start them without quirks. You still recruit them in the game.

Use **Heroes** to change someone already on your roster. Select a portrait to see the hero's saved skin, resolve level, XP, stress and stats.

- Right-click the **Quirks** or **Diseases** heading to add an entry. Right-click an entry to replace or remove it. You can lock and unlock both positive and negative quirks.
- Hover over a quirk or disease to see its ID and any saved evolution countdown. This helps distinguish stages that share a name.
- Right-click a stat or resistance to set a personal modifier. Enter `+2` for two extra points of speed. Changing that to `+3` gives you one more point. Enter percentage changes in percentage points. Use `0` to remove that modifier.

Each change has its own preview. Personal modifiers affect only the selected hero. Resetting them preserves equipment and effects earned in the game. The displayed stats include trinkets, quirks, diseases, afflictions and virtues. Temporary combat bonuses and effects tied to a particular attack or target are excluded.

### Events and quests

Replacing an event clears unclaimed recruitment and revival offers tied to it. Heroes, items and rewards you already received stay yours. Repeating the event can trigger its initial effects again.

On the **Quest Board**, right-click a region heading to create a quest or an existing quest to replace or delete it. You can offer a quest before it would normally appear. The game still decides whether the party can enter and what happens on return. Replacing a Courtyard quest can leave its saved map intact.

### Expedition map and recovery actions

Right-click a room or corridor tile to see its available actions. You can edit battles, curios, treasure chests, traps and obstacles. **Move party here** skips the walk, so events along the route may never trigger.

- **Force complete quest** marks supported objectives complete. Return through the game for settlement. Clearing a required battle can also remove its attached treasure or curio. The editor skips loot and scripts you would have encountered on the way.
- **Force return to town** lets you recover a stuck expedition. The next load opens in town without settling rewards or advancing the week.

Ordinary map edits and forced completion are unavailable during combat, camping, pending loot or transitions. Wave expeditions only allow a forced return. The Old Road tutorial disables map editing and both recovery actions.

## Backups and recovery

For an edit such as changing gold, choose **Preview item changes**, check the old and new values, then select **Apply to save**. If the relevant save or Mod data changes, reload and prepare a fresh preview.

**Automatic battle maintenance can write to your save before you confirm an edit.** Loading, previewing or applying changes can update battles placed by the editor on the current map and saved expeditions, including the Courtyard. If a formation changes number, the editor updates the battle. If the formation disappears, it removes the battle but keeps attached objects and scouting. Canceling a preview leaves completed maintenance in place.

The editor backs up your profile before writing. Paste `%LOCALAPPDATA%\DarkestDungeonSaveEditor` into File Explorer to find `backups`. If a write is interrupted, keep the corresponding backup and `pending` record together. For interrupted maintenance, close the game and reload the save to let the editor recover. See [recovery steps](docs/release-installation.md#logs-backups-and-updates).

## DLC and Mods

The editor uses the Mods enabled in the selected save and follows their load order. If loading reports a missing Mod, check the Workshop ID or the local Mod's title and directory. Restore the missing content or correct the enabled list in the game before reloading.

- Loading a save can create missing `modfiles.txt` lists for enabled Mods.
- Placing a formation from another region may install or update the **Encounter Bridge** in the game's `mods` folder. The editor enables it for the selected profile and puts it first in the load order. Automatic maintenance may also update it.
- Some scripted encounters, ambushes, teleports, hidden rooms and story maps have limited support.

[Report a problem](https://github.com/BzhChara/darkest_dungeon_save_editor/issues) with the editor version and steps to reproduce it. Check logs for personal paths and save details before sharing them.

## Build and test

On Windows, install the .NET 8 SDK or a newer SDK that can target .NET 8. Running the projects from source also requires the .NET 8 Desktop Runtime.

```powershell
dotnet build .\DarkestDungeonSaveEditor.sln -c Release -m:1
dotnet run --project .\tests\DarkestDungeonSaveEditor.ContractTests -c Release --no-build -- . --native-all
dotnet run --project .\tests\DarkestDungeonSaveEditor.ContractTests -c Release --no-build -- . --native-codec
dotnet run --project .\tests\DarkestDungeonSaveEditor.ContractTests -c Release --no-build -- . --native-desktop
```

The [test guide](tests/DarkestDungeonSaveEditor.ContractTests/README.md) covers the isolated fixtures and individual test groups. To launch the desktop app from source, run this command.

```powershell
dotnet run --project .\src\DarkestDungeonSaveEditor.App\DarkestDungeonSaveEditor.App.csproj
```

### Build a release package

Run `.\tools\Publish-Release.ps1` in PowerShell 7.1 or later. It reads `Directory.Build.props` and creates a self-contained Windows x64 ZIP and `SHA256SUMS.txt` under `artifacts/releases`. Publishing to GitHub is a separate step.

## Developer documentation

- [Content and save rules](docs/content-save-rules.md) · [Mod overrides](docs/resource-duplicate-semantics.md) · [DSON codec](docs/dson-codec-migration.md)
- [Hero generation](docs/hero-generation-selection.md) · [Town events](docs/town-events.md) · [Quest board](docs/quest-board-preview.md)
- [Battle map](docs/battle-map-editor-design.md) · [Encounter order and maintenance](docs/encounter-runtime-order.md) · [Quest completion](docs/quest-completion.md)
- [UI and visual tests](docs/design-qa.md) · [Localization](docs/ui-localization.md) · [Local files](docs/local-storage.md) · [Website](docs/github-pages.md)
- [Archived MO2 tools](archive/mo2/README.md), last shipped in `v0.1.0-beta.9`

## License and credits

Copyright (C) 2026 BzhChara and contributors.

Darkest Dungeon Save Editor is free software licensed under the GNU General Public License, version 3 or (at your option) any later version (`GPL-3.0-or-later`). See [LICENSE](LICENSE) for the full terms and [NOTICE](NOTICE) for the project notice and source-code location. The program is provided without warranty, including the implied warranties of merchantability or fitness for a particular purpose.

The [C# DSON codec](docs/dson-codec-migration.md) uses format details from robojumper's implementation. Builds include the [original MIT license](src/DarkestDungeonSaveEditor.Core/Dson/LICENSE) at `licenses/Dson/LICENSE`. Darkest Dungeon game assets and third-party Mod content retain their respective owners' rights and are outside this project's GPL license grant.
