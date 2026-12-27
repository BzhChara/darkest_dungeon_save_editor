using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class QuestBoardPreview
{
    private QuestBoardEditCatalog? _editCatalog;

    private bool UpdateResolvedImages(bool invalidateCache = false)
    {
        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in _editCatalog?.ImagePaths ?? new Dictionary<string, string>()) images[pair.Key] = pair.Value;
        foreach (var pair in _snapshot?.ImagePaths ?? new Dictionary<string, string>()) images[pair.Key] = pair.Value;
        return _assets.SetResolvedImages(images, invalidateCache);
    }

    // Region menus, category counts and both pickers must use the same set.
    private QuestBoardTemplate[] EditChoices(string regionId) =>
        _editCatalog?.Templates.Where(item => item.Quest.Dungeon == regionId && item.UnavailableReason.Length == 0)
            .ToArray() ?? [];

    internal void SynchronizeProfile(QuestBoardSnapshot? snapshot, QuestBoardEditCatalog? catalog, bool contentChanged)
    {
        var snapshotChanged = !ReferenceEquals(_snapshot, snapshot);
        if (!snapshotChanged && ReferenceEquals(_editCatalog, catalog) && !contentChanged) return;
        _editCatalog = catalog;
        if (!snapshotChanged)
        {
            if (UpdateResolvedImages(contentChanged)) RebuildBoard();
            return;
        }
        var previousProfile = _snapshot?.ProfileDirectory;
        if (!string.Equals(previousProfile, snapshot?.ProfileDirectory, StringComparison.OrdinalIgnoreCase)) _regionChoices.Clear();
        _snapshot = snapshot;
        _assets.Layout = snapshot?.Layout ?? new();
        // Follow the shared content policy, including same-path artwork changes.
        // Ordinary save changes keep decoded images and alpha masks when providers
        // are unchanged; entering the tab is not a content refresh boundary.
        UpdateResolvedImages(contentChanged);
        _regions = snapshot?.Regions ?? [];
        _entries = snapshot?.Quests.Select(quest =>
            new QuestBoardEntry(QuestKey(snapshot.ProfileDirectory, quest), quest)).ToArray() ?? [];
        if (!string.Equals(previousProfile, snapshot?.ProfileDirectory, StringComparison.OrdinalIgnoreCase) ||
            !_entries.Any(entry => entry.Key == _selected)) _selected = _entries.FirstOrDefault()?.Key;
        RewardsScroll.ScrollToTop();
        RewardInventoryScroll.ScrollToTop();
        RebuildBoard();
    }

    private static Guid QuestKey(string profile, QuestBoardQuest quest)
    {
        var key = System.Text.Json.JsonSerializer.Serialize(new[] { profile.ToUpperInvariant(), quest.SaveKey,
            quest.Id, quest.Type, quest.Dungeon, quest.Difficulty.ToString(), quest.Length.ToString(), string.Join("\0", quest.GoalIds) });
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    private void UpdateBoardState()
    {
        var available = _profileLoaded && _snapshot is not null;
        BoardBody.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        ProfileRequiredPanel.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        LocalizedUi.Set(BoardEmptyText, TextBlock.TextProperty, () => EditorText.Get(_profileLoaded ? "QuestBoard_NoBoard" : "QuestBoard_LoadFirst"));
        LocalizedUi.Set(BoardStatusText, TextBlock.TextProperty, () =>
            _snapshot is null ? EditorText.Get("QuestBoard_Title") : EditorText.Format("QuestBoard_TaskCount", _entries.Count));
        BoardStatusText.ToolTip = BoardStatusText.Text;
    }

    private void RefreshUnpositionedQuests()
    {
        _updatingUnpositioned = true;
        try
        {
            var unknown = _regions.Where(region => !region.HasLayout).Select(region => region.Id).ToHashSet(StringComparer.Ordinal);
            var rows = _entries.Where(entry => unknown.Contains(entry.RegionId))
                .Select(entry => new { entry.Key, Label = $"{entry.RegionId} · {FormatQuest(entry)}" }).ToArray();
            UnpositionedQuests.ItemsSource = rows;
            UnpositionedQuests.SelectedValue = _selected;
            UnpositionedQuests.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _updatingUnpositioned = false; }
    }

    private void UnpositionedQuests_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingUnpositioned && UnpositionedQuests.SelectedValue is Guid key) SelectQuest(key);
    }
}
