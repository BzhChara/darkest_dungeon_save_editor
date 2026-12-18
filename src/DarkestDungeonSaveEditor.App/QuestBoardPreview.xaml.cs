using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class QuestBoardPreview : UserControl
{
    private readonly QuestBoardPreviewAssets _assets = new();
    private IReadOnlyList<QuestBoardEntry> _entries = [];
    private IReadOnlyList<QuestBoardRegionSnapshot> _regions = [];
    private QuestBoardSnapshot? _snapshot;
    private bool _updatingUnpositioned;
    private Guid? _selected;
    private ContextMenu? _menu;
    private readonly ProfileSelectionDialog _picker = new();
    private Window? _expandedWindow;
    private bool _ready;
    private bool _profileLoaded;
    private readonly Dictionary<(double X, double Y), string> _regionChoices = [];
    private double _selectionAngle = Random.Shared.NextDouble() * 360;

    public event Func<bool>? ProfileBrowseChecking;
    public event Func<QuestBoardEditRequest, Task>? SaveEditRequested;

    public QuestBoardPreview()
    {
        InitializeComponent();
        _ready = true;
    }

    internal IReadOnlyList<QuestBoardEntry> Entries => _entries;
    internal Guid? SelectedKey => _selected;

    internal void SetProfileLoaded(bool loaded)
    {
        _profileLoaded = loaded;
        if (!loaded)
        {
            DismissTransientUi();
            SynchronizeProfile(null, null, contentChanged: false);
        }
        UpdateBoardState();
    }

    private bool CanInteract() => _profileLoaded && IsEnabled && IsVisible &&
        ProfileBrowseChecking?.Invoke() == true;

    private void Preview_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshMapView();
    }

    private void Preview_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_ready) return;
        if (IsVisible)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RefreshMapView));
        }
        else DismissTransientUi();
    }

    private void Preview_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_ready && !IsEnabled) DismissTransientUi();
    }

    internal void DismissTransientUi()
    {
        CloseMenu();
        _picker.Dismiss();
        _expandedWindow?.Close();
        EndPan();
    }

    internal void RefreshLanguage()
    {
        if (!_ready) return;
        CloseMenu();
        RebuildBoard();
    }

    private void RebuildBoard()
    {
        MapCanvas.Children.Clear();
        var backdrop = _assets.QuestImage("quest_select.background.png");
        MissingArtNotice.Visibility = backdrop is null ? Visibility.Visible : Visibility.Collapsed;
        MapBackdrop.Source = backdrop;
        DetailBackdrop.Source = _assets.QuestImage("quest_select.questverbose_bg.png");
        EstateMapIcon.Source = _assets.QuestImage("quest_select.icon.png");

        foreach (var position in _regions.Where(region => region.HasLayout).GroupBy(region => (region.X, region.Y)))
        {
            var alternatives = position.ToArray();
            var selectedRegion = _entries.FirstOrDefault(entry => entry.Key == _selected)?.RegionId;
            var region = alternatives.FirstOrDefault(item => item.Id == selectedRegion) ??
                alternatives.FirstOrDefault(item => item.Id == _regionChoices.GetValueOrDefault(position.Key)) ??
                alternatives.FirstOrDefault(item => _entries.Any(entry => entry.RegionId == item.Id)) ?? alternatives[0];
            _regionChoices[position.Key] = region.Id;
            // The region is a layout container, not an invisible input surface.
            // Only headers and quest buttons intercept the viewport's global menu.
            var panel = new Canvas { Tag = region.Id };
            Canvas.SetLeft(panel, region.X);
            Canvas.SetTop(panel, region.Y);
            AddRegionHeader(panel, region, alternatives);
            var entries = _entries.Where(x => x.RegionId == region.Id).ToArray();
            var columns = region.QuestsPerRow;
            for (var index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                var bounds = _assets.QuestIconBounds(entry.Quest);
                var content = new Grid { Width = bounds.Width, Height = bounds.Height };
                if (entry.Key == _selected)
                {
                    var image = _assets.QuestImage("quest_select_selected.png");
                    var dimensions = QuestBoardPreviewAssets.PixelSize(image, 192, 192);
                    var selected = QuestBoardPreviewAssets.Picture(image, dimensions.Width, dimensions.Height);
                    selected.RenderTransform = new RotateTransform(_selectionAngle, selected.Width / 2, selected.Height / 2);
                    Canvas.SetLeft(selected, _assets.Layout.SelectionOffset.X - bounds.Left);
                    Canvas.SetTop(selected, _assets.Layout.SelectionOffset.Y - bounds.Top);
                    var background = new Canvas { Width = bounds.Width, Height = bounds.Height, IsHitTestVisible = false, Tag = "QuestSelection" };
                    background.Children.Add(selected);
                    content.Children.Add(background);
                }
                content.Children.Add(_assets.QuestIcon(entry.Quest));
                var button = new QuestBoardTaskButton
                {
                    Style = (Style)FindResource("BoardMapButton"), Content = content, Tag = entry.Key,
                    ToolTip = FormatQuest(entry), Width = bounds.Width, Height = bounds.Height,
                    ContainsArtwork = _assets.QuestHitTest(entry.Quest)
                };
                System.Windows.Automation.AutomationProperties.SetName(button, FormatQuest(entry));
                button.Click += (_, _) => SelectQuest(entry.Key);
                button.MouseRightButtonUp += (_, e) =>
                {
                    SelectQuest(entry.Key);
                    ShowMenu(region.Id, entry.Key, MapViewport);
                    e.Handled = true;
                };
                var center = _assets.Layout.QuestCenter(index, columns);
                Canvas.SetLeft(button, center.X + bounds.Left);
                Canvas.SetTop(button, center.Y + bounds.Top);
                panel.Children.Add(button);
            }
            MapCanvas.Children.Add(panel);
        }
        RefreshUnpositionedQuests();
        UpdateBoardState();
        RefreshDetails();
        RefreshMapView();
    }

    private static string FormatQuest(QuestBoardEntry entry) =>
        $"{entry.Quest.Name} · {QuestBoardPreviewData.Difficulty(entry.Quest.Difficulty)} · {QuestBoardPreviewData.Length(entry.Quest.Length)}";

    private void SelectQuest(Guid? key)
    {
        if (!CanInteract()) return;
        _selected = key;
        _selectionAngle = Random.Shared.NextDouble() * 360;
        RewardsScroll.ScrollToTop();
        RewardInventoryScroll.ScrollToTop();
        RebuildBoard();
    }

    private void RefreshDetails()
    {
        var quest = _entries.FirstOrDefault(x => x.Key == _selected)?.Quest;
        RewardPanel.Children.Clear();
        if (quest is null)
        {
            QuestName.Text = EditorText.Get("QuestBoard_SelectTask");
            QuestDescription.Text = QuestSpecs.Text = QuestObjective.Text = CampingText.Text = string.Empty;
            QuestName.ToolTip = QuestDescription.ToolTip = QuestObjective.ToolTip = CampingText.ToolTip = null;
            SizeRewardPanel();
            return;
        }
        QuestName.Text = quest.Name;
        QuestName.ToolTip = quest.Name;
        QuestDescription.Text = quest.Description;
        QuestDescription.ToolTip = quest.Description;
        QuestSpecs.Inlines.Clear();
        QuestSpecs.Inlines.Add(QuestBoardPreviewData.Length(quest.Length) + " | ");
        QuestSpecs.Inlines.Add(new System.Windows.Documents.Run(QuestBoardPreviewData.Difficulty(quest.Difficulty))
        {
            Foreground = new SolidColorBrush(quest.Difficulty switch
            {
                1 => Color.FromRgb(153, 192, 83),
                3 => Color.FromRgb(215, 170, 67),
                _ => Color.FromRgb(212, 74, 60)
            })
        });
        CampingText.Text = quest.HasRandomCamping ? "×?" : $"×{quest.Firewood}";
        CampingText.ToolTip = quest.CampingTooltip.Length > 0 ? quest.CampingTooltip : null;
        QuestObjective.Text = quest.Objective;
        QuestObjective.ToolTip = quest.Objective;
        foreach (var reward in quest.Rewards)
        {
            var slot = CreateRewardSlot(reward.IconPath, reward.Amount.ToString("N0"),
                reward.Rarity.Length > 0 ? reward.Rarity : null);
            slot.ToolTip = $"{reward.Name} ×{reward.Amount:N0}";
            System.Windows.Automation.AutomationProperties.SetName(slot, (string)slot.ToolTip);
            if (_assets.Image(reward.IconPath) is null)
                slot.Children.Add(new TextBlock
                {
                    Text = reward.Name, TextWrapping = TextWrapping.Wrap, Width = 72,
                    Margin = new Thickness(4, 35, 0, 0), Foreground = (Brush)FindResource("GoldBrush")
                });
            RewardPanel.Children.Add(slot);
        }
        SizeRewardPanel();
    }

    internal ContextMenu CreateTaskMenu(string regionId, Guid? key)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("BattleMapContextMenuStyle") };
        MenuItem Item(string label, MapMenuIcon icon) => new()
        {
            Header = label,
            Icon = MapMenuIcons.Create(icon, file => _assets.Image("panels/icons_map/" + file)),
            Style = (Style)FindResource("BattleMapMenuItemStyle")
        };
        void AddCategories(string label, MapMenuIcon icon, Guid? replacing)
        {
            var root = Item(EditorText.Get(label), icon);
            var choices = EditChoices(regionId);
            root.IsEnabled = choices.Length > 0 && SaveEditRequested is not null;
            var groups = choices.Select(item => item.Quest)
                .Select(quest => (quest.Category, Type: quest.Category is null ? quest.Type : string.Empty)).Distinct()
                    .OrderBy(group => group.Category is { } category ? (int)category : int.MaxValue).ThenBy(group => group.Type);
            foreach (var (category, nativeType) in groups)
            {
                var count = choices.Count(choice => MatchesCategory(choice, category, nativeType));
                var child = Item((category is { } known ? QuestBoardPreviewData.CategoryName(known) : nativeType) + $" ({count})", category switch
                {
                    QuestBoardCategory.Cleanse or QuestBoardCategory.Wave => MapMenuIcon.Battle,
                    QuestBoardCategory.KillBoss => MapMenuIcon.Boss,
                    QuestBoardCategory.InventoryActivate or QuestBoardCategory.Activate => MapMenuIcon.Curio,
                    QuestBoardCategory.Gather => MapMenuIcon.Treasure,
                    _ => MapMenuIcon.Attachment
                });
                child.Tag = category;
                child.IsEnabled = count > 0;
                child.Click += async (_, e) =>
                {
                    e.Handled = true;
                    if (CanInteract()) await OpenPickerAsync(regionId, category, nativeType, replacing);
                };
                root.Items.Add(child);
            }
            menu.Items.Add(root);
        }
        if (key is { } taskKey)
        {
            AddCategories("QuestBoard_Replace", MapMenuIcon.Replace, taskKey);
            var remove = Item(EditorText.Get("QuestBoard_Delete"), MapMenuIcon.Remove);
            remove.IsEnabled = SaveEditRequested is not null;
            remove.Click += async (_, e) =>
            {
                e.Handled = true;
                if (!CanInteract()) return;
                if (_snapshot is { } snapshot && _entries.FirstOrDefault(item => item.Key == taskKey)?.Quest is { } quest)
                {
                    CloseMenu();
                    if (SaveEditRequested is { } handler)
                        await handler(new(QuestBoardEditKind.Delete, snapshot.SourceSha256, quest.SaveKey));
                }
            };
            menu.Items.Add(remove);
        }
        else AddCategories("QuestBoard_Add", MapMenuIcon.Add, null);
        return menu;
    }

    private void ShowMenu(string regionId, Guid? key, UIElement target)
    {
        if (!CanInteract()) return;
        CloseMenu();
        _menu = CreateTaskMenu(regionId, key);
        _menu.PlacementTarget = target;
        _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    internal ContextMenu CreateRegionMenu()
    {
        var menu = new ContextMenu { Style = (Style)FindResource("BattleMapContextMenuStyle") };
        var root = new MenuItem
        {
            Header = EditorText.Get("QuestBoard_Add"), Style = (Style)FindResource("BattleMapMenuItemStyle"),
            Icon = MapMenuIcons.Create(MapMenuIcon.Add, file => _assets.Image("panels/icons_map/" + file))
        };
        var regions = _editCatalog?.Regions ?? [];
        foreach (var region in regions)
        {
            if (!EditChoices(region.Id).Any()) continue;
            var regional = CreateTaskMenu(region.Id, null);
            var categories = (MenuItem)regional.Items[0];
            regional.Items.Clear();
            categories.Header = region.Name;
            root.Items.Add(categories);
        }
        root.IsEnabled = root.Items.Count > 0 && SaveEditRequested is not null;
        menu.Items.Add(root);
        return menu;
    }

    private void Viewport_ShowRegionMenu(object sender, MouseButtonEventArgs e)
    {
        if (!CanInteract()) return;
        CloseMenu();
        _menu = CreateRegionMenu();
        _menu.PlacementTarget = MapViewport;
        _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _menu.IsOpen = true;
        e.Handled = true;
    }

    private void UnpositionedQuests_ShowMenu(object sender, MouseButtonEventArgs e)
    {
        if (UnpositionedQuests.SelectedValue is Guid key && _entries.FirstOrDefault(item => item.Key == key) is { } entry)
        {
            ShowMenu(entry.RegionId, key, UnpositionedQuests);
            e.Handled = true;
        }
    }

    private void CloseMenu()
    {
        if (_menu is not null) _menu.IsOpen = false;
        _menu = null;
    }

    private static bool MatchesCategory(QuestBoardTemplate item, QuestBoardCategory? category, string nativeType) =>
        category is not null ? item.Quest.Category == category : item.Quest.Category is null && item.Quest.Type == nativeType;

    private async Task OpenPickerAsync(string regionId, QuestBoardCategory? category, string nativeType, Guid? replacing)
    {
        if (!CanInteract()) return;
        var choices = EditChoices(regionId).Where(choice => MatchesCategory(choice, category, nativeType)).ToArray();
        if (choices.Length == 0) return;
        var snapshot = _snapshot;
        CloseMenu();
        var previous = _entries.FirstOrDefault(x => x.Key == replacing);
        var regionName = _regions.FirstOrDefault(item => item.Id == regionId)?.Name ??
            EditorText.ContentName(_editCatalog?.Regions.FirstOrDefault(item => item.Id == regionId)?.LocalizedName ?? BilingualContentName.Empty, regionId);
        var dialog = new QuestBoardPreviewDialog(regionName,
            category is { } known ? QuestBoardPreviewData.CategoryName(known) : nativeType,
            choices, previous?.Quest, _assets)
        {
            Owner = _expandedWindow ?? Window.GetWindow(this)
        };
        if (!_picker.Show(dialog) || dialog.SelectedChoice is not { } choice) return;
        if (ReferenceEquals(snapshot, _snapshot) && snapshot is not null && CanInteract() && SaveEditRequested is { } handler)
            await handler(new(replacing is null ? QuestBoardEditKind.Create : QuestBoardEditKind.Replace,
                snapshot.SourceSha256, previous?.Quest.SaveKey, choice.Key));
    }

}
