using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using PlutoLab.App.Services;
using PlutoLab.App.ViewModels;
using PlutoLab.App.Views;

namespace PlutoLab.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public static ServiceProvider BuildServices() => new ServiceCollection()
        .AddSingleton<IClientFactory, ClientFactory>()
        .AddSingleton<ConnectionService>()
        .AddSingleton<AnalyzerViewModel>()
        .AddSingleton<GeneratorViewModel>()
        .AddSingleton<SelfCalViewModel>()
        .AddSingleton<DiagnosticsViewModel>()
        .AddSingleton<ShellViewModel>()
        .BuildServiceProvider();

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var services = BuildServices();
            var shell = services.GetRequiredService<ShellViewModel>();
            var args = desktop.Args ?? [];
            string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

            var shot = Arg("--screenshot");
            if (shot is null)                                   // evidence runs always use a clean simulation
            {
                shell.SettingsPath = AppSettings.DefaultPath;
                shell.Load(AppSettings.Load(AppSettings.DefaultPath));
            }
            if (Enum.TryParse<ConnectionKind>(Arg("--connect"), true, out var kind)) shell.Kind = kind;
            shell.SelectedView = Arg("--view") switch { "sg" => 1, "cal" => 2, "diag" => 3, _ => 0 };

            var window = new MainWindow { DataContext = shell };
            if (Arg("--size")?.Split('x') is [var w, var h] && double.TryParse(w, out var width) && double.TryParse(h, out var height))
                (window.Width, window.Height) = (width, height);
            desktop.MainWindow = window;
            desktop.ShutdownRequested += (_, _) => Task.Run(async () => await services.DisposeAsync()).Wait(3000);
            window.Opened += async (_, _) =>
            {
                await shell.Connect();
                if (Enum.TryParse<DisplayMode>(Arg("--mode"), true, out var mode))
                    shell.Analyzer.Display = AnalyzerViewModel.Modes.Single(m => m.Mode == mode);
                if (shot is null) return;
                await services.GetRequiredService<ConnectionService>().SendAsync("SA INIT:CONT ON");
                foreach (var marker in new[] { "MARK1:MAX", "MARK2:TRAC 2", "MARK2:MAX:NEXT", "MARK3:STAT ON" })
                    await services.GetRequiredService<ConnectionService>().SendAsync("SA CALC:" + marker);
                if (shell.SelectedView == 2) { shell.SelfCal.Confirmed = true; await shell.SelfCal.StartCommand.ExecuteAsync(null); }
                if (shell.SelectedView == 3) { shell.Diagnostics.Scale = 0.02m; await shell.Diagnostics.StartCommand.ExecuteAsync(null); }
                DispatcherTimer.RunOnce(() => { window.Screenshot(shot); window.Close(); }, TimeSpan.FromSeconds(shell.SelectedView >= 2 ? 15 : 5));
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
