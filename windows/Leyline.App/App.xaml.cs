// SPDX-License-Identifier: Apache-2.0

using Leyline.Client;
using Microsoft.UI.Xaml;

namespace Leyline.App;

public partial class App : Application
{
    private MainWindow? window;

    public App()
    {
        // WinUI ends the process with a code that names nothing, so the reason is written down first.
        UnhandledException += (_, e) => WriteCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrash(e.ExceptionObject);
        InitializeComponent();
    }

    private static void WriteCrash(object reason)
    {
        try
        {
            var folder = Path.GetDirectoryName(SocketPath.Default()) ?? Path.GetTempPath();
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "app.log"), $"{DateTimeOffset.Now:O} {reason}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // There is nowhere left to say it.
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new MainWindow(new RadioSession(engine: new Engine()));
        window.Activate();
    }
}
