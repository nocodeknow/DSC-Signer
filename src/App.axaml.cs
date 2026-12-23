using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace DscSigner;

public class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(Certificates.FromWindowsStore);
            desktop.MainWindow = window;
            // Lets "Open with" and dropping a PDF on the app icon work.
            if (desktop.Args is [var path, ..]) window.Opened += async (_, _) => await window.OpenAsync(path);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
