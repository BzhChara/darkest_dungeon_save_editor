# Installing Darkest Dungeon Save Editor

You need **Windows 10 or 11 (x64)**, a local installation of Darkest Dungeon and an existing save. The editor includes the .NET 8 runtime. You don't need to install Java or .NET separately.

## Download and start

### GitHub

1. Open [GitHub Releases](https://github.com/BzhChara/darkest_dungeon_save_editor/releases) and find the release marked **Latest**.
2. Under **Assets**, download `DarkestDungeonSaveEditor-v<version>-win-x64.zip`. The **Source code** archives don't contain the Windows app.
3. Extract the entire ZIP into a folder you can write to. Run `DarkestDungeonSaveEditor.App.exe` from that folder. Keep the `zh-CN` and `licenses` folders with it.

To check the download, get `SHA256SUMS.txt` from the same release. In PowerShell, open your download folder and run the command below with your ZIP's filename. Compare the entire hash with the one in `SHA256SUMS.txt`.

```powershell
Get-FileHash -Algorithm SHA256 .\DarkestDungeonSaveEditor-v1.0.0-win-x64.zip
```

### Steam Workshop

[Subscribe to the editor](https://steamcommunity.com/sharedfiles/filedetails/?id=3807749028) and wait for Steam to finish downloading. In the Steam library that contains Darkest Dungeon, open `steamapps\workshop\content\262060\3807749028\editor` and run `DarkestDungeonSaveEditor.App.exe`. You can leave this item unchecked in the game's Mod list. If you want a standalone copy, copy the entire `editor` folder.

## First use

**Close Darkest Dungeon and make a separate copy of the save folder before loading.** Steam Cloud can replace your local changes with an older copy. To disable it for Darkest Dungeon, open the game's **Properties** in Steam and go to **General**.

1. Open **Language** to choose English, Simplified Chinese or **Follow system**.
2. Click **Discover** to fill in Steam paths, or enter them yourself. Check the account and slot. Discovery selects `profile_0` when available, which may be a different campaign from the one you last played.
3. Click **Load save**. If the editor reports missing content, check the paths and restore the listed DLC or Mods before trying again.
4. Choose a tab. **Stagecoach** creates candidates in town. **Heroes** edits a recruited hero in town or on an expedition. Select a portrait and right-click a quirk, disease, stat or resistance to see the available actions.
5. Review the proposed changes and confirm. If the editor reports that the save or its content has changed, reload it and make a new preview.

### Choosing folders

| Field | What to select |
| --- | --- |
| Game directory | The Darkest Dungeon folder containing `dungeons` and `monsters`. |
| Steam Workshop directory | `steamapps\workshop\content\262060` in the game's Steam library. Leave it blank if your save uses no Workshop Mods. |
| Local Mod directory | The game's `mods` folder. Select it even when it's empty. |
| Save profile directory | The folder containing `persist.game.json`. A typical Steam path ends in `userdata\<account>\262060\remote\profile_1`. |

### What can change when you load a save

Loading can create missing `modfiles.txt` lists for enabled Mods. Placing a battle can install or update the Encounter Bridge Mod in the game's `mods` folder.

**Automatic maintenance can write changes before you confirm an edit.** Loading, previewing and applying changes can update the Bridge and battles the editor placed on the current map or on saved maps such as the Courtyard. The editor backs up the affected save before writing. Canceling a preview leaves completed maintenance in place.

## Logs, backups and updates

Paste `%LOCALAPPDATA%\DarkestDungeonSaveEditor` into File Explorer's address bar.

- **Backups** are in `backups`. If a write fails, the editor first tries to restore the original files.
- **Interrupted writes** leave records in `pending\saves` or `pending\maintenance`. Keep the record and its matching backup. For interrupted maintenance, close the game and reload the profile so the editor can recover.
- **Battle history** is in `battle-history`. Keep it so the editor can identify battles it placed.
- **Session logs** are in `logs` beside the EXE. Check for personal paths and save details before sharing a log in a [bug report](https://github.com/BzhChara/darkest_dungeon_save_editor/issues). Include the editor version and steps to reproduce the problem.

To update a standalone copy, close the editor and extract the new ZIP into a fresh folder. If your previous version kept recovery records inside backups, finish any interrupted write with that version before switching. The current editor leaves those backups in place and looks for recovery records in `pending`.

## Scope and licenses

See the [README](https://github.com/BzhChara/darkest_dungeon_save_editor#readme) for map restrictions and Mod support. This independent community project has no affiliation with Red Hook Studios. Game files and player saves are excluded from the download.

The editor uses GPL-3.0-or-later. See `LICENSE` and `NOTICE`. The package includes robojumper's MIT notice in `licenses/Dson/LICENSE` and .NET notices in `licenses/Microsoft.NETCore.App` and `licenses/Microsoft.WindowsDesktop.App`.
