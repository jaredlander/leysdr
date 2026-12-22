// SPDX-License-Identifier: Apache-2.0

using Leyline.Client;
using Microsoft.UI.Xaml;

namespace Leyline.App;

public partial class App : Application
{
    private MainWindow? window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new MainWindow(new RadioSession(engine: new Engine()));
        window.Activate();
    }
}
