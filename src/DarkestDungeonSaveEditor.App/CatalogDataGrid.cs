using System.Windows.Controls;

namespace DarkestDungeonSaveEditor.App;

// WPF loses the row index of its range anchor after an ItemsSource reset.
// Keep the clicked key across filters and batch selection changes into one notification.
public sealed class CatalogDataGrid : DataGrid
{
    internal string? RangeAnchor { get; set; }

    internal void SelectRows(IEnumerable<object> rows, bool append = false)
    {
        var wanted = rows.ToHashSet();
        BeginUpdateSelectedItems();
        try
        {
            foreach (var row in SelectedItems.Cast<object>().ToArray())
                if (!wanted.Remove(row) && !append) SelectedItems.Remove(row);
            foreach (var row in wanted) SelectedItems.Add(row);
        }
        finally { EndUpdateSelectedItems(); }
    }
}
