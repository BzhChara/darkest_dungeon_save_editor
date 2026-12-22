using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class PersonalStatsDialog : Window
{
    private readonly RecruitedHero _hero;
    private readonly Dictionary<PersonalStat, TextBox> _fields = [];
    internal IReadOnlyDictionary<string, float> Changes { get; private set; } = new Dictionary<string, float>();

    internal PersonalStatsDialog(RecruitedHero hero, string? focus, IReadOnlyDictionary<string, float>? draft)
    {
        InitializeComponent();
        _hero = hero;
        Hero.Text = RosterPresentation.Hero(hero);
        foreach (var grid in new[] { Attributes, Resistances })
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(114) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(21) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
            Caption(grid, EditorText.Get("Roster_Current"), 1, "TextSecondaryBrush");
            Caption(grid, EditorText.Get("Roster_Adjust"), 2, "TextSecondaryBrush");
        }
        foreach (var stat in PersonalStat.All)
        {
            var grid = stat.Resistance ? Resistances : Attributes;
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
            var name = EditorText.Get(stat.Label);
            Caption(grid, name, 0, "TextPrimaryBrush");
            Caption(grid, RosterPresentation.Value(hero.Stats, stat), 1, "GoldBrush");
            if (stat.Percent) Caption(grid, "%", 3, "TextSecondaryBrush");
            var value = hero.Personal.GetValueOrDefault(stat.Key);
            var box = new TextBox
            {
                Text = RosterPresentation.Input(stat, draft?.GetValueOrDefault(stat.Key, value) ?? value),
                MinHeight = 0, Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(4, 2, 4, 2), TextAlignment = TextAlignment.Right,
                ToolTip = name, VerticalContentAlignment = VerticalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetName(box, name);
            box.GotKeyboardFocus += (_, _) => box.SelectAll();
            Place(grid, box, 2);
            _fields.Add(stat, box);
        }
        Loaded += (_, _) =>
        {
            var box = _fields.First(p => p.Key.Key == (focus ?? "max_hp")).Value;
            box.Focus();
            box.SelectAll();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeWindowTheme.ApplyDarkTitleBar(this);
    }

    private void Caption(Grid grid, string text, int column, string brush) =>
        Place(grid, new TextBlock
        {
            Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource(brush),
            Margin = column == 3 ? new Thickness(0) : new Thickness(8, 0, 8, 0),
            TextAlignment = column == 1 ? TextAlignment.Right : column == 2 ? TextAlignment.Center : TextAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text
        }, column);

    private static void Place(Grid grid, UIElement item, int column)
    {
        Grid.SetRow(item, grid.RowDefinitions.Count - 1);
        Grid.SetColumn(item, column);
        grid.Children.Add(item);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        foreach (var field in _fields.Values) field.Text = "0";
        Problem.Text = "";
    }

    internal static bool TryAmount(string text, PersonalStat stat, out float amount)
    {
        amount = 0;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return false;
        amount = (float)(number / stat.Scale);
        return float.IsFinite(amount) && (number == 0 || amount != 0);
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        var edits = new Dictionary<string, float>();
        foreach (var (stat, field) in _fields)
        {
            if (!TryAmount(field.Text, stat, out var value))
            {
                Problem.Text = EditorText.Get(stat.Label) + " · " + EditorText.Get("Roster_InvalidAmount");
                field.Focus();
                return;
            }
            if (value != _hero.Personal.GetValueOrDefault(stat.Key)) edits.Add(stat.Key, value);
        }
        if (edits.Count == 0)
        {
            Problem.Text = EditorText.Get("Roster_Unchanged");
            return;
        }
        Changes = edits;
        DialogResult = true;
    }
}
