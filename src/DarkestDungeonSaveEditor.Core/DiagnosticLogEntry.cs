namespace DarkestDungeonSaveEditor.Core;

public enum DiagnosticLogLevel
{
    Trace,
    Information,
    Warning,
    Error
}

public sealed record DiagnosticLogEntry(DiagnosticLogLevel Level, string Message)
{
    internal string? FileDetails { get; init; }
    public string FileMessage => FileDetails is null ? Message : Message + Environment.NewLine + FileDetails;
}
