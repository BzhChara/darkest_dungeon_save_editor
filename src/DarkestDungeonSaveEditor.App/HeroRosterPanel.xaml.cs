using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class HeroRosterPanel : UserControl
{
    private sealed record Row(RecruitedHero Hero, BitmapSource? Portrait, BitmapSource? Badge, BitmapSource? Mask, BitmapSource? Band)
    {
        public string Name => Hero.Name.Length == 0 ? Hero.Id : Hero.Name;
        public string Level => Hero.Level?.ToString(CultureInfo.InvariantCulture) ?? "–";
        public double ExperienceHeight => 40 * (Hero.Resolve?.Progress ?? 0);
        public string ResolveInfo => Hero.Resolve is { } r
            ? EditorText.Format("Roster_Level", Level) + "\n" + (r.Next is int next
                ? EditorText.Format("Roster_Xp", r.Xp, next) : EditorText.Format("Roster_MaxXp", r.Xp))
            : EditorText.Format("Roster_Level", Level);
        public string Profession => EditorText.ContentName(Hero.ClassName, Hero.ClassId);
        public string Title => Hero.Level is >= 0 and <= 6
            ? EditorText.Get($"Roster_Resolve_{Hero.Level}") + (EditorText.IsChinese ? "" : " ") + Profession : Profession;
        public string Description => $"{Name} · {Profession} · {EditorText.Format("Roster_Level", Level)}";
    }

    private readonly Dictionary<string, BitmapSource?> _baseImages = new(StringComparer.Ordinal);
    private CancellationTokenSource? _render;
    private string? _selection;
    private bool _dirty;
    internal HeroRoster? Source { get; private set; }
    internal event Func<RosterCommand, Task>? EditRequested;
    internal event Func<bool>? CanEdit;
    internal RecruitedHero? SelectedHero => (HeroesList.SelectedItem as Row)?.Hero;
    internal Task ArtworkReady { get; private set; } = Task.CompletedTask;

    public HeroRosterPanel()
    {
        InitializeComponent();
        PositiveQuirks.SizeChanged += (_, _) => FitTraits(PositiveQuirks);
        NegativeQuirks.SizeChanged += (_, _) => FitTraits(NegativeQuirks);
        Diseases.SizeChanged += (_, _) => FitTraits(Diseases);
        PortraitArea.SizeChanged += (_, e) =>
        {
            // Convert the whole column to the original frame's units before reserving 10% on each side.
            if (PortraitArea.TransformToDescendant(PortraitFrame) is not { } transform) return;
            var column = transform.TransformBounds(new Rect(e.NewSize));
            Arch.Width = column.Width * .8;
            Canvas.SetLeft(Arch, column.Left + column.Width * .1);
        };
        StatColumn.SizeChanged += (_, _) =>
        {
            var height = StatColumn.ActualHeight;
            TextElement.SetFontSize(StatColumn, height switch { < 360 => 12, < 480 => 14, _ => 16 });
            var size = height switch { < 360 => 12, < 410 => 14, < 520 => 16, _ => 18 };
            TextElement.SetFontSize(Attributes, size);
            TextElement.SetFontSize(Resistances, size);
        };
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) =>
        {
            _render?.Cancel();
            _dirty = true;
        };
    }

    internal void SetRoster(HeroRoster? roster)
    {
        if (ReferenceEquals(Source, roster)) return;
        Source = roster;
        if (roster is null) _selection = null;
        _render?.Cancel();
        _baseImages.Clear();
        HeroesList.ItemsSource = null;
        Sheet.DataContext = null;
        TraitTitle.ContextMenu = TraitArea.ContextMenu = DiseasesTitle.ContextMenu = Diseases.ContextMenu =
            StatsTitle.ContextMenu = ResistsTitle.ContextMenu = null;
        Standing.Source = null;
        GuildHeader.Background = null;
        PositiveQuirks.Content = NegativeQuirks.Content = Diseases.Content = null;
        StressPips.Children.Clear();
        StressPips.ToolTip = null;
        Attributes.Children.Clear();
        Resistances.Children.Clear();
        RefreshLanguage();
    }

    internal void RefreshLanguage()
    {
        _dirty = true;
        if (IsLoaded) Refresh();
    }

    private void Refresh()
    {
        if (!_dirty) return;
        _dirty = false;
        bool empty = Source is null || Source.Heroes.Count == 0;
        Sheet.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        Notice.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Message.Text = EditorText.Get(Source is null ? "Roster_Unloaded" : "Roster_Empty");
        if (Source is null || empty) return;
        CountText.Text = Source.Heroes.Count.ToString(CultureInfo.InvariantCulture);
        RosterHeader.Source = Frame(800, 275, 512, 43);
        QuirkBand.Source = Frame(208, 117, 512, 43);
        DiseaseBand.Source = Frame(794, 602, 512, 43);
        StatBand.Source = Frame(210, 345, 512, 43);
        ResistanceBand.Source = Frame(794, 438, 512, 43);
        TraitBackdrop.Source = Frame(208, 160, 512, 185);
        DiseaseEmblem.Source = Frame(794, 645, 512, 119);
        StatusFrame.Source = Frame(14, 113, 193, 149);
        Arch.Source = Frame(14, 262, 193, 476);
        StatBackdrop.Source = Frame(210, 388, 512, 105);
        ResistBackdrop.Source = Frame(794, 481, 512, 121);
        var band = Crop(BaseImage("campaign/town/roster/rosterelement.background.png"), 16, 4, 378, 47);
        var portraits = new Dictionary<string, BitmapSource?>(StringComparer.OrdinalIgnoreCase);
        BitmapSource? Portrait(string? path)
        {
            if (path is null) return null;
            if (!portraits.TryGetValue(path, out var bitmap)) portraits[path] = bitmap = HeroArtwork.Image(path);
            return bitmap;
        }
        var mask = Crop(BaseImage("shared/resolve_level_bar/resolve_level_bar_mask.png"), 7, 2, 20, 56);
        var rows = Source.Heroes.Select(h => new Row(h, Portrait(h.Appearance?.Portrait), h.Level is { } level
            ? BaseImage($"shared/resolve_level_bar/resolve_level_bar_number_background_lvl{level}.png") : null, mask, band)).ToArray();
        HeroesList.ItemsSource = rows;
        HeroesList.SelectedItem = rows.FirstOrDefault(r => r.Hero.Id == _selection) ?? rows[0];
        HeroesList.ScrollIntoView(HeroesList.SelectedItem);
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HeroesList.SelectedItem is not Row row) return;
        _selection = row.Hero.Id;
        _render?.Cancel();
        ArtworkReady = ShowAsync(row);
    }

    private async Task ShowAsync(Row row)
    {
        using var request = new CancellationTokenSource();
        _render = request;
        try
        {
            Sheet.DataContext = row;
            GuildHeader.Background = null;
            Standing.Source = null;
            MissingArt.Visibility = Visibility.Collapsed;
            ShowStress(row.Hero.Stress);
            ShowTraits(row.Hero);
            ShowStats(row.Hero);
            var files = row.Hero.Appearance;
            var token = request.Token;
            var header = await Task.Run(() => files?.GuildHeader is string path ? HeroArtwork.Image(path) : null, token);
            if (token.IsCancellationRequested) return;
            if (header != null)
                GuildHeader.Background = new ImageBrush(header) { Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Top };
            var idle = await Task.Run(() => HeroArtwork.Render(files?.Idle, token), token);
            if (token.IsCancellationRequested) return;
            if (idle is null)
            {
                MissingArt.Visibility = Visibility.Visible;
                return;
            }
            Canvas.SetLeft(Standing, idle.Bounds.X);
            Canvas.SetTop(Standing, idle.Bounds.Y);
            Standing.Width = idle.Bounds.Width;
            Standing.Height = idle.Bounds.Height;
            Standing.Source = idle.Bitmap;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_render, request)) _render = null;
        }
    }

    // Frame coordinates refer to the original game atlas, never a Mod's layout.
    private BitmapSource? BaseImage(string path)
    {
        if (!_baseImages.TryGetValue(path, out var image))
            _baseImages[path] = image = Source?.GameDirectory is { } root ? HeroArtwork.Image(Path.Combine(root, path)) : null;
        return image;
    }

    private static BitmapSource? Crop(BitmapSource? source, int x, int y, int w, int h) =>
        source is null || source.PixelWidth < x + w || source.PixelHeight < y + h ? null :
            new CroppedBitmap(source, new Int32Rect(x, y, w, h));

    private BitmapSource? Frame(int x, int y, int w, int h) =>
        Crop(BaseImage("shared/character/characterpanel_frames.png"), x, y, w, h);

    private Brush Ink(string key) => (Brush)FindResource(key);

    private void ShowStress(double? stress)
    {
        StressPips.Children.Clear();
        StressPips.ToolTip = stress is double value
            ? EditorText.Format("Roster_Stress", value.ToString("0.##", CultureInfo.InvariantCulture)) : null;
        if (stress is null) return;
        int count = (int)Math.Round(Math.Clamp(stress.Value, 0, 200) / 10, MidpointRounding.AwayFromZero);
        for (int i = 0; i < 10; i++)
        {
            var kind = i >= count ? "empty" : i + 10 < count ? "full_overstressed" : "full";
            StressPips.Children.Add(new Image { Source = BaseImage($"overlays/stress_pip_{kind}.png"), Stretch = Stretch.None });
        }
    }

    private void ShowTraits(RecruitedHero hero)
    {
        var traits = hero.Quirks;
        TraitTitle.ContextMenu = TraitArea.ContextMenu = TraitMenu(hero, false);
        DiseasesTitle.ContextMenu = Diseases.ContextMenu = TraitMenu(hero, true);
        void Populate(ScrollViewer list, IEnumerable<RosterQuirk> items, string brush)
        {
            bool right = list == NegativeQuirks;
            var rows = new UniformGrid { Columns = 1, VerticalAlignment = VerticalAlignment.Top };
            foreach (var q in items)
            {
                var text = EditorText.ContentName(q.Name, q.Id);
                var line = new DockPanel
                {
                    Margin = new Thickness(7, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
                    Background = Brushes.Transparent, ContextMenu = TraitMenu(hero, q.Disease, q),
                    ToolTip = q.Locked ? $"{text} · {EditorText.Get(q.Positive == false ? "Roster_Reinforced" : "Roster_Locked")}" : text
                };
                if (q.Locked && !q.Disease)
                {
                    var icon = new Image { Width = 14, Height = 14, Margin = new Thickness(3, 0, 3, 0),
                        Source = BaseImage(right ? "shared/character/seriousquirk.png" : "shared/character/lockquirk.png") };
                    DockPanel.SetDock(icon, right ? Dock.Right : Dock.Left);
                    line.Children.Add(icon);
                }
                line.Children.Add(new TextBlock
                {
                    Text = text, Foreground = Ink(q.Positive == null && !q.Disease ? "StatText" : brush),
                    TextAlignment = right ? TextAlignment.Right : q.Disease ? TextAlignment.Center : TextAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
                });
                rows.Children.Add(line);
            }
            list.Content = rows;
            FitTraits(list);
            list.ScrollToTop();
        }
        Populate(PositiveQuirks, traits.Where(q => !q.Disease && q.Positive != false), "PositiveTrait");
        Populate(NegativeQuirks, traits.Where(q => !q.Disease && q.Positive == false), "NegativeTrait");
        Populate(Diseases, traits.Where(q => q.Disease), "DiseaseText");
    }

    private void FitTraits(ScrollViewer list)
    {
        if (list.Content is not UniformGrid rows) return;
        var visible = list == Diseases ? Math.Clamp((int)(list.ActualHeight / 17), 1, 3) : 5;
        rows.Rows = Math.Max(visible, rows.Children.Count);
        bool overflow = rows.Rows > visible;
        list.Focusable = overflow;
        list.VerticalScrollBarVisibility = overflow ? ScrollBarVisibility.Visible : ScrollBarVisibility.Disabled;
        rows.Height = list.ActualHeight * rows.Rows / visible;
    }

    private void ShowStats(RecruitedHero hero)
    {
        var stats = hero.Stats;
        StatsTitle.ContextMenu = ResistsTitle.ContextMenu = PersonalMenu(hero, null);
        Attributes.Children.Clear();
        Resistances.Children.Clear();
        // The base sheet fills the left column first. Resistance names use the
        // original game colors and their own icons. Both sections have four rows.
        FrameworkElement Cell(string label, string key, string value, bool resistance = false)
        {
            var name = EditorText.Get(label);
            var tip = $"{name}  {value}";
            if (stats.HasMissingData) tip += "\n" + EditorText.Get("Roster_MissingData");
            foreach (var stat in RosterPresentation.ForCell(key))
                if (hero.Personal.TryGetValue(stat.Key, out var amount))
                    tip += "\n" + EditorText.Format("Roster_Correction", EditorText.Get(stat.Label),
                        RosterPresentation.Amount(stat, amount));
            var cell = new DockPanel { Margin = new Thickness(10, 0, 10, 0), ToolTip = tip,
                Background = Brushes.Transparent, ContextMenu = PersonalMenu(hero, key) };
            var number = new TextBlock { Text = value, VerticalAlignment = VerticalAlignment.Center, Foreground = Ink("StatText"),
                Margin = new Thickness(4, 0, 0, 0) };
            DockPanel.SetDock(number, Dock.Right);
            cell.Children.Add(number);
            if (resistance)
                cell.Children.Add(new Image { Source = BaseImage($"shared/resistance/resistance_icon_{key}.png"),
                    Width = 17, MaxHeight = 17, Margin = new Thickness(0, 0, 5, 0) });
            cell.Children.Add(new TextBlock
            {
                Text = name, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Ink(resistance ? "Resist_" + key : "StatText")
            });
            return cell;
        }
        static void AddRow(UniformGrid section, FrameworkElement left, FrameworkElement? right = null)
        {
            var line = new UniformGrid { Columns = 2, Rows = 1 };
            line.Children.Add(left);
            if (right is not null) line.Children.Add(right);
            section.Children.Add(line);
        }
        FrameworkElement Field(string key)
        {
            var stat = PersonalStat.ByKey[key];
            return Cell(stat.Label, stat.Key, RosterPresentation.Value(stats, stat), stat.Resistance);
        }
        string range = stats.Values.ContainsKey("damage_low") && stats.Values.ContainsKey("damage_high")
            ? RosterPresentation.Value(stats, PersonalStat.ByKey["damage_low"]) + "–" +
              RosterPresentation.Value(stats, PersonalStat.ByKey["damage_high"]) : "–";
        AddRow(Attributes, Field("max_hp"), Field("attack_rating"));
        AddRow(Attributes, Field("defense_rating"), Field("crit_chance"));
        AddRow(Attributes, Field("protection_rating"), Cell("Roster_Damage", "damage_low", range));
        AddRow(Attributes, Field("speed_rating"));
        AddRow(Resistances, Field("stun"), Field("move"));
        AddRow(Resistances, Field("poison"), Field("bleed"));
        AddRow(Resistances, Field("disease"), Field("debuff"));
        AddRow(Resistances, Field("death_blow"), Field("trap"));
    }
}
