using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

public partial class App : Application
{
    private readonly Mutex? _instance = TryRegisterInstance(@"Local\DarkestDungeonSaveEditor");
    private readonly string? _languageLoadError;
    internal DesktopCodecSession CodecSession { get; private set; } =
        DesktopCodecSession.Create([], AppContext.BaseDirectory);

    public App()
    {
        var preference = EditorLanguageSettings.Load(EditorLanguageSettings.DefaultPath, out _languageLoadError);
        EditorText.Initialize(preference, System.Globalization.CultureInfo.CurrentUICulture);
    }

    internal static Mutex? TryRegisterInstance(string name)
    {
        // Existence of the named object is the registration. Close a duplicate
        // handle before showing the notice so it cannot keep the name alive.
        var instance = new Mutex(false, name, out var created);
        if (created) return instance;
        instance.Dispose();
        return null;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (_instance is null)
        {
            MessageBox.Show(EditorText.Get("App_AlreadyRunning"), EditorText.Get("MainWindow_001"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        CrashDiagnostics.SetStage("Application: startup");
        try
        {
            CodecSession = DesktopCodecSession.Create(e.Args, AppContext.BaseDirectory);
            CrashDiagnostics.RecordStatus($"DSON codec: {CodecSession.Identity}; native test build: {DesktopCodecSession.IsNativeTestBuild}");
        }
        catch (ArgumentException ex)
        {
            CrashDiagnostics.RecordException("Application: codec selection", ex);
            MessageBox.Show(ex.Message, EditorText.Get("MainWindow_001"), MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }
        if (_languageLoadError is not null)
            CrashDiagnostics.RecordStatus(EditorText.Format("Language_LoadFailed", _languageLoadError), DiagnosticLogLevel.Warning);
        try
        {
            CrashDiagnostics.RecordStatus(RuntimeLogIdentity.Describe(typeof(App).Assembly) +
                EditorText.Format("App_001", CrashDiagnostics.LogFilePath));
        }
        catch (Exception ex)
        {
            CrashDiagnostics.RecordException("Application: startup identity", ex);
        }
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        base.OnStartup(e);
        new MainWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        base.OnExit(e);
        _instance?.Dispose();
    }

    private static void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        CrashDiagnostics.RecordException("DispatcherUnhandledException", e.Exception);
        // Keep the default fatal behavior. The concrete exception must be known
        // before deciding whether it is safe to continue using the WPF window.
    }

    private static void OnAppDomainUnhandledException(
        object sender,
        UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception ??
            new InvalidOperationException($"Unhandled non-Exception object: {e.ExceptionObject}");
        CrashDiagnostics.RecordException(
            "AppDomain.UnhandledException",
            exception,
            $"IsTerminating={e.IsTerminating}");
    }

    private static void OnUnobservedTaskException(
        object? sender,
        UnobservedTaskExceptionEventArgs e)
    {
        CrashDiagnostics.RecordException("TaskScheduler.UnobservedTaskException", e.Exception);
    }
}

internal static class CrashDiagnostics
{
    private static readonly Lazy<SessionLogFile> SessionLog = new(() => new SessionLogFile(
        SaveEditorLocations.ResolveLogDirectory(AppContext.BaseDirectory), DateTimeOffset.Now, Environment.ProcessId));
    private static string _stage = "Application: not started";

    public static string LogFilePath => SessionLog.Value.FilePath;

    public static void SetStage(string stage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        Interlocked.Exchange(ref _stage, stage);
        WriteEntry("Stage", null, stage, DiagnosticLogLevel.Trace);
    }

    public static void RecordException(
        string source,
        Exception exception,
        string? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(exception);
        WriteEntry(source, exception, details, DiagnosticLogLevel.Error);
    }

    public static void RecordStatus(string message, DiagnosticLogLevel level = DiagnosticLogLevel.Information)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        WriteEntry("Status", null, message, level);
    }

    public static void RecordCatalogDiagnostics(CatalogDiagnosticBatch batch)
    {
        try
        {
            foreach (var entry in batch.Drain())
            {
                RecordStatus(entry.Message, entry.Level);
            }
        }
        catch (Exception ex)
        {
            RecordException("Catalog diagnostics: flush", ex);
        }
    }

    private static void WriteEntry(
        string source,
        Exception? exception,
        string? details,
        DiagnosticLogLevel level)
    {
        try
        {
            var builder = new StringBuilder()
                .AppendLine("---")
                .AppendLine($"Time: {DateTimeOffset.Now:O}")
                .AppendLine($"Source: {source}")
                .AppendLine($"Level: {level}")
                .AppendLine($"Stage: {Volatile.Read(ref _stage)}")
                .AppendLine($"ProcessId: {Environment.ProcessId}")
                .AppendLine($"ManagedThreadId: {Environment.CurrentManagedThreadId}")
                .AppendLine($"ApartmentState: {Thread.CurrentThread.GetApartmentState()}");
            if (!string.IsNullOrWhiteSpace(details))
            {
                builder.AppendLine($"Details: {details}");
            }

            if (exception is not null)
            {
                builder.AppendLine("Exception:").AppendLine(exception.ToString());
            }

            SessionLog.Value.Append(builder.ToString());
        }
        catch
        {
            // Diagnostics must never replace the original failure.
        }
    }
}
