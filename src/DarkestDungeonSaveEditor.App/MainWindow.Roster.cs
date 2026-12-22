using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class MainWindow
{
    private readonly ProfileSelectionDialog _rosterDialog = new();

    private async Task EditRosterAsync(RosterCommand command)
    {
        if (RosterPanel.Source is not { } roster || _heroCatalog is not { } catalog) return;
        bool Current() => !_catalogCloseRequested && RosterTab.IsSelected &&
            ReferenceEquals(roster, RosterPanel.Source) && ReferenceEquals(command.Hero, RosterPanel.SelectedHero);
        RosterEdit? draft = null;
        RosterEdit? Choose()
        {
            var hero = command.Hero;
            if (command.Action == RosterAction.Personal)
            {
                if (command.Clear)
                    return new(hero.Id, command.Action, Changes: RosterPresentation.ForCell(command.Focus)
                        .Where(s => hero.Personal.ContainsKey(s.Key)).ToDictionary(s => s.Key, _ => 0f));
                var dialog = new PersonalStatsDialog(hero, command.Focus, draft?.Changes) { Owner = this };
                return _rosterDialog.Show(dialog) ? new(hero.Id, command.Action, Changes: dialog.Changes) : null;
            }
            if (!command.OpensDialog) return new(hero.Id, command.Action, command.Original!.Id);
            var picker = new InitialQuirkSelectionDialog(catalog,
                new RosterQuirkSelection(catalog, hero, command.Disease, command.Original),
                RosterPresentation.Hero(hero), draft?.Additions ?? []) { Owner = this };
            return _rosterDialog.Show(picker)
                ? new(hero.Id, command.Action, command.Original?.Id, picker.SelectedQuirkIds) : null;
        }

        void Report(Exception error)
        {
            CrashDiagnostics.RecordException("Roster edit", error, command.Action.ToString());
            AppendStatusSafely(error.Message, "Roster edit", DiagnosticLogLevel.Error);
            ThemedDialog.ShowMessage(this, error.Message, EditorText.Get("Roster_Confirm"), ThemedDialogKind.Error);
        }

        try
        {
            while (Current() && BattleMapPanel_ProfileBrowseChecking())
            {
                draft = Choose();
                if (draft == null || !Current() || !await CheckProfileBeforeOperationAsync(requireUnchanged: true) ||
                    !Current() || _catalogSnapshotReader?.CurrentSnapshot is not { } snapshot) return;
                var back = false;
                await RunProfileEditAsync(async () =>
                {
                    InvalidatePreparedEdit();
                    var version = _gameStateVersion;
                    var service = new SaveEditService(_codec, _saveLocations, _gameRunningProbe);
                    PreparedRosterEdit prepared;
                    try { prepared = await Task.Run(() => service.PrepareRosterEditAsync(snapshot, roster, draft)); }
                    catch (RosterInputException error) when (command.OpensDialog)
                    {
                        _cancelledBeforeWrite = true;
                        ThemedDialog.ShowMessage(this, error.Message, EditorText.Get("Roster_Confirm"), ThemedDialogKind.Error);
                        back = true;
                        return;
                    }
                    var summary = RosterPresentation.Describe(prepared.Preview);
                    var message = summary + "\n\n" + EditorText.Get("Roster_Write");
                    bool StillValid() => Current() && !ObserveGameProcess() && version == _gameStateVersion;
                    if (!StillValid() || !ThemedDialog.ConfirmEdit(this, _rosterDialog, message, EditorText.Get("Roster_Confirm"),
                            command.OpensDialog, out back) || !StillValid())
                    {
                        _cancelledBeforeWrite = true;
                        return;
                    }
                    var result = await Task.Run(() => service.CommitAsync(prepared));
                    _completedCommit = new ProfileCatalogCommit(result);
                    AppendStatusSafely(summary + Environment.NewLine + EditorText.Format("QuestBoard_Backup", result.BackupDirectory),
                        "Roster edit applied");
                });
                if (!back) break;
            }
        }
        catch (Exception error) { Report(error); }
    }
}
