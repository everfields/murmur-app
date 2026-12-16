using Avalonia;
using Murmur.Abstractions;

namespace Murmur.App;

/// <summary>Entry point.</summary>
public static class Program
{
    /// <summary>Starts the app, or runs a headless self-test.</summary>
    /// <param name="args">Command line. <c>--selftest</c> exits without showing UI.</param>
    /// <returns>0 on success.</returns>
    [STAThread]
    public static int Main(string[] args)
    {
        PlatformFactory.InstallResolver();

        // The published single-file exe is the only artifact CI can run end to end, and a
        // GitHub runner cannot show a window. This branch exercises startup — assembly
        // loading, native library resolution out of the self-extracted bundle, model
        // discovery — and exits, which is the class of failure that only appears after
        // publishing.
        if (args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
        {
            return SelfTest.Run();
        }

        // Do this before Avalonia, Composition, model loading or hotkey registration.
        // Reopening the shortcut must show the tray instance, not compete with it.
        using var instance = PlatformFactory.CreateAppInstance();
        if (OperatingSystem.IsWindows() && instance is null)
        {
            Console.Error.WriteLine("Murmur could not initialize its Windows instance coordinator.");
            return 1;
        }
        if (instance is { IsPrimary: false })
        {
            instance.ActivateExisting();
            return 0;
        }
        return BuildAvaloniaApp(instance).StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Configures Avalonia. Also used by the headless test host.</summary>
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null);

    private static AppBuilder BuildAvaloniaApp(IAppInstance? instance) =>
        AppBuilder.Configure(() => new App(instance))
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
