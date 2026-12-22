using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    // WPF permits one Application per process. A full run shares this host across UI groups.
    private static async Task RunWpfContractsAsync(Func<Task> verify)
    {
        var completion = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var dispatcher = app.Dispatcher;
                var checks = dispatcher.InvokeAsync(() => VerifyAndShutdownAsync(app, verify)).Task.Unwrap();

                // Shutdown queues cleanup on the dispatcher. Let WPF finish it before reporting the test result.
                app.Run();
                checks.GetAwaiter().GetResult();
                completion.SetResult(dispatcher);
            }
            catch (Exception error) { completion.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Dispatcher ui;
        try { ui = await completion.Task.ConfigureAwait(false); }
        finally { thread.Join(); }
        Assert(ui.HasShutdownFinished && Application.Current is null && !thread.IsAlive,
            "WPF tests must finish shutting down the application, dispatcher and UI thread before returning.");
    }

    private static async Task VerifyAndShutdownAsync(Application app, Func<Task> verify)
    {
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(typeof(MainWindow).Assembly.Location)!);
            while (!File.Exists(Path.Combine(directory.FullName, "DarkestDungeonSaveEditor.sln"))) directory = directory.Parent!;
            app.Resources = LoadContractTheme(directory.FullName);
            await verify();
        }
        finally { app.Shutdown(); }
    }

    private static ResourceDictionary LoadContractTheme(string repositoryRoot)
    {
        var theme = XDocument.Load(Path.Combine(repositoryRoot, "src/DarkestDungeonSaveEditor.App/App.xaml")).Root!;
        var resources = new XElement(theme.Name.Namespace + "ResourceDictionary",
            theme.Attributes().Where(a => a.IsNamespaceDeclaration), theme.Element(theme.Name.Namespace + "Application.Resources")!.Elements());
        resources.SetAttributeValue(XNamespace.Xmlns + "local", "clr-namespace:DarkestDungeonSaveEditor.App;assembly=DarkestDungeonSaveEditor.App");
        return (ResourceDictionary)XamlReader.Parse(resources.ToString(), new ParserContext
        {
            BaseUri = new Uri("pack://application:,,,/DarkestDungeonSaveEditor.App;component/")
        });
    }
}
