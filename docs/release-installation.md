# Installing Darkest Dungeon Save Editor

## Requirements

- Windows 10/11, x64.
- A local Darkest Dungeon installation and save profile.

The Windows x64 package includes the C# save reader and writer and the .NET 8 runtime. No separate .NET or Java installation is required. Keep all extracted files together, including the `zh-CN` and `licenses` folders.

## Download and start

1. Open [GitHub Releases](https://github.com/BzhChara/darkest_dungeon_save_editor/releases) and choose the version marked **Latest** for the current stable release.
2. Download `DarkestDungeonSaveEditor-v<version>-win-x64.zip` and `SHA256SUMS.txt` from the same release. The automatically generated **Source code** archives are for developers; they do not contain the runnable application.
3. Optionally verify the ZIP in PowerShell with `Get-FileHash -Algorithm SHA256 .\DarkestDungeonSaveEditor-v<version>-win-x64.zip`. Replace `<version>` with the downloaded version and compare the complete hash with `SHA256SUMS.txt`.
4. Extract the entire ZIP to a writable folder. Do not run the EXE inside the archive or copy it out alone.
5. Run `DarkestDungeonSaveEditor.App.exe` from the extracted folder. The compact **Language** menu offers **Follow system**, **Simplified Chinese**, and **English**. Starting with `v0.1.0-beta.4`, new installations follow the system language and changes apply immediately. Keep the included `zh-CN` resource directory. The original `v0.1.0-beta.1` ZIP uses Simplified Chinese only; `beta.2` and `beta.3` apply language changes on the next startup.

## First use

1. Close Darkest Dungeon before loading for the first time or applying changes, and keep a separate copy of the save profile you intend to edit.
2. Use **Discover**, or enter the game, local-Mod and save paths manually. Choose the game folder containing both `dungeons` and `monsters`. The local-Mod path must be its `mods` folder, even if it contains no Mods. The Workshop path is optional unless the save enables Workshop items. Check that the selected profile is the one you intend to edit.
3. Select **Load save** and wait for loading and the first synchronization to finish. If the game folder lacks the expected base files or an enabled Mod, DLC or DLC feature cannot be found, loading stops before manifest preparation and battle maintenance. Check the reported path, local title, Workshop ID or DLC name, correct the installation or paths and reload. Missing manifests for resolved Mods may be prepared during this explicit load.
4. Choose an operation and review the proposed changes before confirming. Relevant save or content changes require a new preview. Events, the Stagecoach and the quest board require a town profile.

To edit a recruited hero, open **Heroes** in town or on an expedition and select a portrait. Right-click a quirk, disease, stat or resistance to see the available actions. Use **Stagecoach** to create new candidates.

The editor disables loading and editing while the game runs. After the game exits, it synchronizes before enabling editing. It also checks saves and content at operation boundaries. Map menus use the loaded snapshot. Confirmed map writes run the full check. Editing resumes after the affected pages refresh. If synchronization fails, select **Load save** to retry.

**Automatic battle maintenance can write changes before you confirm an edit.** When you load, generate a preview or apply an edit, synchronization can back up and update editor-placed battles on current and saved maps and update the Encounter Bridge Mod. Preview preparation uses temporary copies for the edit you selected. Canceling the preview leaves completed maintenance in place.

## Logs, backups and updates

- Only one editor can run per Windows login session. A second launch displays a notice and exits without starting a new session log. The standalone editor keeps session logs in `logs` beside the EXE. Check for local paths and save details before sharing logs.
- The editor stores its data under `%LOCALAPPDATA%\DarkestDungeonSaveEditor`. It saves a full profile backup in `backups` before writing. If a write fails, it first tries to restore the originals kept during replacement.
- Keep `battle-history` for automatic battle maintenance. If an operation is interrupted, keep the record in `pending\saves` or `pending\maintenance` and its corresponding backup. For interrupted maintenance, close the game and reload the save so the editor can recover from that backup.
- Before updating from a version that stored these records inside backups, resolve any interrupted writes with that version. The old backup files remain available, but the new editor no longer reads their battle or interruption records.
- Close the editor and extract the new release into a new folder. Keep files from different versions separate.
- `v0.1.0-beta.9` was the final release with the optional MO2 compatibility patch and Mod Order Converter.
- Report a problem through [GitHub Issues](https://github.com/BzhChara/darkest_dungeon_save_editor/issues), including the release version and reproduction steps.

## Scope and licenses

This is an independent offline editor, not an official Darkest Dungeon tool. Scripted encounters, special ambush/teleport behavior and hidden/story maps are not fully supported. Compatibility with every Mod is not guaranteed. See the [project README](https://github.com/BzhChara/darkest_dungeon_save_editor#readme) for the supported operations and write safeguards.

The editor is licensed under `GPL-3.0-or-later`. See `LICENSE` and `NOTICE`. The C# codec uses format details from robojumper's work and includes the original MIT notice at `licenses/Dson/LICENSE`. The .NET runtime licenses and notices are under `licenses/Microsoft.NETCore.App` and `licenses/Microsoft.WindowsDesktop.App`. Darkest Dungeon and third-party Mod content retain their respective owners' rights. The download excludes game installations and user saves.
