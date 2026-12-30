using HantekDso.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace HantekDso.App;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            AppLog.Write("Unhandled WinUI exception: " + args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            AppLog.Write("Unhandled AppDomain exception: " + args.ExceptionObject);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Write("Unobserved task exception: " + args.Exception);
            args.SetObserved();
        };
    }

    public static App CurrentApp => (App)Current;
    public static AppHost Host { get; private set; } = null!;
    public static MainWindow Window { get; private set; } = null!;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        string[] commandLine = Environment.GetCommandLineArgs();
        bool simulator = HasFlag(commandLine, "--simulator") ||
                         Environment.GetEnvironmentVariable("HANTEK_DSO_SIMULATOR") is "1" or "true" or "TRUE";
        (int port, bool explicitPort) = ResolveMcpPort(commandLine);
        AppLog.Write($"Launch args: {string.Join(' ', commandLine)}; mcpPort={port}; simulator={simulator}");

        Host = new AppHost(DispatcherQueue.GetForCurrentThread(), port, allowPortFallback: !explicitPort, startSimulator: simulator);
        Window = new MainWindow();
        Window.Activate();
        _ = Window.InitializeAsync();
    }

    public async Task ShutdownAsync()
    {
        try
        {
            await Host.DisposeAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Shutdown error: " + ex);
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static (int Port, bool Explicit) ResolveMcpPort(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--mcp-port", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out int parsed) && parsed is > 0 and <= 65535)
            {
                return (parsed, true);
            }
        }

        string? env = Environment.GetEnvironmentVariable("HANTEK_DSO_MCP_PORT");
        if (int.TryParse(env, out int envPort) && envPort is > 0 and <= 65535)
        {
            return (envPort, true);
        }

        return (McpHttpServer.DefaultPort, false);
    }
}
