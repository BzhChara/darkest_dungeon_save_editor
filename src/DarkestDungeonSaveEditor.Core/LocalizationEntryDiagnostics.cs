namespace DarkestDungeonSaveEditor.Core;

internal sealed class LocalizationEntryDiagnostics(string path)
{
    private const int SampleLimit = 3;
    private readonly List<(string Identity, string ReasonKey, int? Index)> _samples = [];
    private int _count;

    // Display normalization may add skips that do not apply to the raw hero-name pool.
    public LocalizationEntryDiagnostics Copy()
    {
        var copy = new LocalizationEntryDiagnostics(path) { _count = _count };
        copy._samples.AddRange(_samples);
        return copy;
    }

    public void Skip(string identity, string reasonKey, int? index = null)
    {
        _count++;
        if (_samples.Count < SampleLimit)
        {
            var label = identity.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            if (label.Length > 120)
            {
                label = label[..120] + "…";
            }

            _samples.Add((label, reasonKey, index));
        }
    }

    // Publish only after the file's structural checks have succeeded.
    public void AppendTo(ICollection<string> issues)
    {
        if (_count > 0)
        {
            // One build may serve readers on both sides of a UI language switch.
            var culture = EditorText.Culture;
            var separator = EditorText.Get("Text_FieldSeparator", culture);
            var examples = _samples.Select(sample =>
            {
                var label = sample.Index is int index
                    ? EditorText.Format(culture, sample.Identity, index) : sample.Identity;
                return label + EditorText.Get("Text_LabelSeparator", culture) + EditorText.Get(sample.ReasonKey, culture);
            });
            issues.Add(CatalogIssueCode.PartialLocalization + path + "';" +
                       EditorText.Format(culture, "LocalizationEntryDiagnostics_001", _count) +
                       EditorText.Format(culture, "LocalizationEntryDiagnostics_002", string.Join(separator, examples)) +
                       (_count > SampleLimit ? separator + "…" : string.Empty));
        }
    }
}
