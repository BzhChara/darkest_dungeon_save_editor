using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class BattleMapView : UserControl
{
    private void RenderSnapshot(BattleMapSnapshot snapshot, bool fitToView)
    {
        DismissProfileMenu();
        if (snapshot.IsTutorialRaid || snapshot.IsWaveBattle)
        {
            // Detach every map edit target. Only wave raids retain force-town recovery.
            var titleKey = snapshot.IsTutorialRaid ? "BattleMapView_Tutorial_Title" : "BattleMapView_WaveBattle_Title";
            var messageKey = snapshot.IsTutorialRaid ? "BattleMapView_Tutorial_Message" : "BattleMapView_WaveBattle_Message";
            ShowUnavailableState(messageKey);
            LocalizedUi.Set(EmptyStateTitleTextBlock, TextBlock.TextProperty, () => EditorText.Get(titleKey));
            LocalizedUi.Set(MapSelectionTextBlock, TextBlock.TextProperty, () => string.Empty);
            _encounterCatalog = null;
            _roomAttachmentCatalog = null;
        }
        else
        {
            BuildSnapshotMap(snapshot);
            ShowMapSurface();
            LocalizedUi.Set(MapSelectionTextBlock, TextBlock.TextProperty, () => EditorText.Format("BattleMapView_MapConstruction_003", snapshot.RoomCount, snapshot.CorridorCount) +
                EditorText.Format("BattleMapView_MapConstruction_004", _cells.Count));
        }
        _selectedCell = null;
        _currentSnapshot = snapshot;
        UpdateForceActionAvailability();
        UpdateMapBadge();
        LocalizedUi.Set(MapTitleTextBlock, TextBlock.TextProperty, () => EditorText.Format("BattleMapView_MapConstruction_002", _profileId ?? EditorText.Get("BattleMapView_MapConstruction_001"), FormatDungeon(snapshot.DungeonId), snapshot.Difficulty));
        SnapshotRefreshed?.Invoke(snapshot);

        if (fitToView && !snapshot.IsWaveBattle && !snapshot.IsTutorialRaid)
        {
            _fitToView = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitMapToViewport));
        }
        else if (_isRaidAvailable)
        {
            // Refresh may change map bounds while preserving the user's zoom/pan.
            UpdateZoomText();
        }
    }

    private void BuildSnapshotMap(BattleMapSnapshot snapshot)
    {
        var visibleTiles = snapshot.Areas
            .SelectMany(area => area.Kind == BattleMapAreaKind.Corridor
                ? area.Tiles.Where(tile => tile.StaticType == 1)
                : area.Tiles)
            .ToArray();
        if (visibleTiles.Length == 0)
        {
            throw new InvalidDataException(EditorText.Get("BattleMapView_MapConstruction_005"));
        }

        var minimumX = visibleTiles.Min(tile => tile.MapX);
        var maximumX = visibleTiles.Max(tile => tile.MapX);
        var minimumY = visibleTiles.Min(tile => tile.MapY);
        var maximumY = visibleTiles.Max(tile => tile.MapY);
        var stagedWidth = Math.Max(320, (maximumX - minimumX) * MapGridTileSize + MapContentMargin * 2);
        var stagedHeight = Math.Max(240, (maximumY - minimumY) * MapGridTileSize + MapContentMargin * 2);
        var stagedCells = new List<PrototypeMapCell>(visibleTiles.Length);

        foreach (var area in snapshot.Areas)
        {
            foreach (var tile in area.Tiles.Where(tile =>
                         area.Kind != BattleMapAreaKind.Corridor || tile.StaticType == 1))
            {
                var kind = area.Kind == BattleMapAreaKind.Room
                    ? PrototypeCellKind.Room
                    : PrototypeCellKind.Corridor;
                var content = ConvertContent(tile.Content);
                var contentLabel = FormatSnapshotContent(tile.Content, tile.RawContent);
                if (kind == PrototypeCellKind.Room &&
                    string.Equals(area.AreaId, snapshot.EntranceAreaId, StringComparison.Ordinal))
                {
                    content = PrototypeContent.Entrance;
                    contentLabel = EditorText.Get("BattleMapView_CellVisuals_011");
                }
                else if (kind == PrototypeCellKind.Room &&
                         string.Equals(area.AreaId, snapshot.FinalRoomId, StringComparison.Ordinal))
                {
                    content = PrototypeContent.Boss;
                    contentLabel = EditorText.Get("BattleMapView_MapConstruction_006");
                }

                var centerX = MapContentMargin + (tile.MapX - minimumX) * MapGridTileSize;
                var centerY = MapContentMargin + (tile.MapY - minimumY) * MapGridTileSize;
                var hasParty =
                    string.Equals(area.AreaId, snapshot.PartyAreaId, StringComparison.Ordinal) &&
                    snapshot.PartyTileIndex == tile.TileIndex;
                stagedCells.Add(CreateCell(
                    $"{area.AreaId}.{tile.TileId}",
                    kind,
                    centerX,
                    centerY,
                    ConvertKnowledge(tile.Knowledge),
                    content,
                    hasParty,
                    contentLabel,
                    tile.RawContent,
                    tile.MashIndex,
                    tile.MashType,
                    tile.HasResidualContentBinding,
                    area.AreaId,
                    tile.TileId));
            }
        }

        // Construct every visual before touching the live canvas. A malformed or partially
        // written snapshot can therefore never erase or half-replace the previous complete map.
        CloseActiveContextMenu();
        MapCanvas.Children.Clear();
        _cells.Clear();
        MapCanvas.Width = stagedWidth;
        MapCanvas.Height = stagedHeight;
        foreach (var cell in stagedCells)
        {
            _cells.Add(cell);
            AttachCellToMap(cell);
        }
    }

    private static PrototypeKnowledge ConvertKnowledge(BattleMapTileKnowledge knowledge) => knowledge switch
    {
        BattleMapTileKnowledge.Scouted => PrototypeKnowledge.Scouted,
        BattleMapTileKnowledge.Visited => PrototypeKnowledge.Visited,
        _ => PrototypeKnowledge.Unknown
    };

    private static PrototypeContent ConvertContent(BattleMapTileContent content) => content switch
    {
        BattleMapTileContent.Battle or BattleMapTileContent.Ambush => PrototypeContent.Battle,
        BattleMapTileContent.Trap => PrototypeContent.Trap,
        BattleMapTileContent.Obstacle => PrototypeContent.Obstacle,
        BattleMapTileContent.Hunger => PrototypeContent.Hunger,
        BattleMapTileContent.Happening or
            BattleMapTileContent.GuardedCurio or
            BattleMapTileContent.Curio or
            BattleMapTileContent.AmbushCurio => PrototypeContent.Curio,
        BattleMapTileContent.Treasure or
            BattleMapTileContent.GuardedTreasure or
            BattleMapTileContent.AmbushTreasure => PrototypeContent.Treasure,
        BattleMapTileContent.SecretDoor => PrototypeContent.SecretDoor,
        _ => PrototypeContent.None
    };

    private static string FormatSnapshotContent(BattleMapTileContent content, int rawContent) => content switch
    {
        BattleMapTileContent.Nothing => EditorText.Get("BattleMapView_CellVisuals_010"),
        BattleMapTileContent.Battle => EditorText.Get("BattleMapView_CellVisuals_013"),
        BattleMapTileContent.Ambush => EditorText.Get("BattleMapView_MapConstruction_009"),
        BattleMapTileContent.Trap => EditorText.Get("BattleMapView_CellVisuals_014"),
        BattleMapTileContent.Obstacle => EditorText.Get("BattleMapView_CellVisuals_017"),
        BattleMapTileContent.Happening => EditorText.Get("BattleMapView_MapConstruction_010"),
        BattleMapTileContent.GuardedCurio => EditorText.Get("BattleMapView_MapConstruction_011"),
        BattleMapTileContent.Curio => EditorText.Get("BattleMapView_CellVisuals_012"),
        BattleMapTileContent.Hunger => EditorText.Get("BattleMapView_CellVisuals_018"),
        BattleMapTileContent.Treasure => EditorText.Get("BattleMapView_CellVisuals_015"),
        BattleMapTileContent.GuardedTreasure => EditorText.Get("BattleMapView_MapConstruction_012"),
        BattleMapTileContent.AmbushCurio => EditorText.Get("BattleMapView_MapConstruction_013"),
        BattleMapTileContent.AmbushTreasure => EditorText.Get("BattleMapView_MapConstruction_014"),
        BattleMapTileContent.SecretDoor => EditorText.Get("BattleMapView_CellVisuals_019"),
        _ => EditorText.Format("BattleMapView_MapConstruction_015", rawContent)
    };

    private static string FormatDungeon(string dungeonId)
    {
        var name = dungeonId switch
        {
            "ruins" => EditorText.Get("BattleMapView_MapConstruction_016"),
            "warrens" => EditorText.Get("BattleMapView_MapConstruction_017"),
            "weald" => EditorText.Get("BattleMapView_MapConstruction_018"),
            "cove" => EditorText.Get("BattleMapView_MapConstruction_019"),
            "courtyard" => EditorText.Get("BattleMapView_MapConstruction_020"),
            "farmstead" => EditorText.Get("BattleMapView_MapConstruction_021"),
            "darkestdungeon" => EditorText.Get("BattleMapView_MapConstruction_022"),
            _ => string.Empty
        };
        return string.IsNullOrWhiteSpace(name) ? dungeonId : $"{name} / {dungeonId}";
    }

    private void AttachCellToMap(PrototypeMapCell cell)
    {
        MapCanvas.Children.Add(cell.Visual);
    }

    private PrototypeMapCell CreateCell(
        string id,
        PrototypeCellKind kind,
        double centerX,
        double centerY,
        PrototypeKnowledge knowledge,
        PrototypeContent content,
        bool hasParty,
        string? contentLabel,
        int rawContent,
        int mashIndex,
        int mashType,
        bool hasResidualContentBinding,
        string sourceAreaId,
        string sourceTileId)
    {
        var size = kind == PrototypeCellKind.Room ? 64 : 24;
        var baseImage = new Image
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(baseImage, BitmapScalingMode.HighQuality);
        var contentMarkerImage = new Image
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(contentMarkerImage, BitmapScalingMode.HighQuality);
        var completionMarkerImage = new Image
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(completionMarkerImage, BitmapScalingMode.HighQuality);
        var partyMarkerImage = new Image
        {
            Width = kind == PrototypeCellKind.Room ? 43 : 27,
            Height = kind == PrototypeCellKind.Room ? 41 : 26,
            Margin = kind == PrototypeCellKind.Room
                ? new Thickness(0, -7, 0, 0)
                : new Thickness(0, -9, 0, 0),
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(partyMarkerImage, BitmapScalingMode.HighQuality);
        var fallbackIcon = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            FontFamily = new FontFamily("SimSun, Segoe UI Symbol"),
            FontSize = kind == PrototypeCellKind.Room ? 25 : 14,
            FontWeight = FontWeights.Bold,
            IsHitTestVisible = false
        };
        var selectionOverlay = new Border
        {
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            IsHitTestVisible = false
        };
        var visual = new Grid
        {
            Width = size,
            Height = size,
            Background = Brushes.Transparent,
            SnapsToDevicePixels = true,
            Cursor = Cursors.Hand
        };
        visual.Children.Add(baseImage);
        visual.Children.Add(contentMarkerImage);
        visual.Children.Add(completionMarkerImage);
        visual.Children.Add(fallbackIcon);
        visual.Children.Add(partyMarkerImage);
        visual.Children.Add(selectionOverlay);
        Canvas.SetLeft(visual, centerX - size / 2);
        Canvas.SetTop(visual, centerY - size / 2);

        var cell = new PrototypeMapCell(
            id,
            kind,
            knowledge,
            content,
            hasParty,
            visual,
            baseImage,
            contentMarkerImage,
            completionMarkerImage,
            partyMarkerImage,
            fallbackIcon,
            selectionOverlay,
            rawContent,
            mashIndex,
            mashType,
            hasResidualContentBinding,
            sourceAreaId,
            sourceTileId)
        {
            ContentLabel = contentLabel
        };
        visual.PreviewMouseLeftButtonDown += (_, e) =>
        {
            SelectCell(cell);
            e.Handled = true;
        };
        visual.PreviewMouseRightButtonDown += (_, _) => SelectCell(cell);
        visual.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            // Browsing uses the loaded snapshot. The final confirmation performs
            // the full content check before any Bridge or save write can begin.
            if (!CanBrowseProfile() || !_cells.Contains(cell)) return;
            var menu = BuildContextMenu(cell);
            menu.IsOpen = true;
        };

        RefreshCellVisual(cell);
        return cell;
    }

}
