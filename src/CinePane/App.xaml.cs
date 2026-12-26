using System;
using System.IO;
using System.Runtime.InteropServices;
using CinePane.Playback;
using Microsoft.UI.Xaml;

namespace CinePane;

public partial class App : Application
{
    // Keep automated UI runs separate from the user's window placement and credential vault.
    internal static readonly string ProfileSuffix =
        Guid.TryParse(Environment.GetEnvironmentVariable("CINEPANE_PROFILE"), out var id) ? $".{id:N}" : "";

    [STAThread]
    public static void Main() => XamlGeneratedProgram.XamlGeneratedMain();

    private MainWindow? window;

    public App()
    {
        NativeLibrary.SetDllImportResolver(typeof(Mpv).Assembly, (name, _, _) =>
            name == Mpv.Library ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, name)) : 0);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new MainWindow();
        window.Activate();
    }
}
