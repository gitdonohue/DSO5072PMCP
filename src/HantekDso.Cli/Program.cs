using System.Text.Json;
using System.Text.Json.Serialization;
using HantekDso.Core.Services;
using HantekDso.Core.Settings;
using HantekDso.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HantekDso.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<int> Main(string[] args)
    {
        string command = args.Length > 0 && !args[0].StartsWith('-') ? args[0].ToLowerInvariant() : "mcp";
        string[] rest = args.Length > 0 && !args[0].StartsWith('-') ? args[1..] : args;
        string? device = GetOption(rest, "--device");

        switch (command)
        {
            case "devices":
                return ListDevices();
            case "probe":
            {
                await using ScopeService scope = new();
                return await ProbeAsync(scope, device ?? "auto").ConfigureAwait(false);
            }
            case "mcp":
                return await RunMcpServerAsync(device).ConfigureAwait(false);
            case "help":
            case "--help":
            case "-h":
                PrintHelp();
                return 0;
            default:
                Console.Error.WriteLine($"Unknown command '{command}'.");
                PrintHelp();
                return 2;
        }
    }

    private static int ListDevices()
    {
        ScopeService scope = new();
        Console.WriteLine(JsonSerializer.Serialize(new { devices = scope.DiscoverDevices() }, JsonOptions));
        return 0;
    }

    private static async Task<int> ProbeAsync(ScopeService scope, string device)
    {
        try
        {
            ScopeSettings settings = await scope.ConnectAsync(device).ConfigureAwait(false);
            var capture = await scope.CaptureWaveformAsync(4, allowScreenFallback: true, timeoutSeconds: 15, origin: "cli").ConfigureAwait(false);
            var screenshot = await scope.ReadScreenshotAsync().ConfigureAwait(false);
            string pngPath = Path.Combine(Path.GetTempPath(), "opencode", "hantek-probe.png");
            Directory.CreateDirectory(Path.GetDirectoryName(pngPath)!);
            await File.WriteAllBytesAsync(pngPath, screenshot.ToPng()).ConfigureAwait(false);

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                connected = true,
                simulated = scope.Connection?.IsSimulated ?? false,
                transport = scope.Connection?.TransportName,
                timebase = new { index = settings.TimebaseIndex, secondsPerDiv = settings.SecondsPerDiv() },
                trigger = new { state = settings.TriggerStateText, frequencyHz = settings.TriggerFrequencyHz },
                channels = capture.Traces.Select(t => new
                {
                    label = t.Label,
                    points = t.TimeSeconds.Length,
                    approximate = capture.Approximate,
                    measurements = t.Measurements,
                }),
                screenshotPng = pngPath,
            }, JsonOptions));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Probe failed: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunMcpServerAsync(string? device)
    {
        await using ScopeService scope = new();
        McpActivitySink activity = new();
        if (!string.IsNullOrWhiteSpace(device) && !device.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await scope.ConnectAsync(device).ConfigureAwait(false);
                await Console.Error.WriteLineAsync($"[hantek-dso-mcp] Connected: {scope.Connection?.DeviceName} ({scope.Connection?.TransportName}). MCP is on stdio.");
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"[hantek-dso-mcp] Could not connect to '{device}': {ex.Message} The MCP server will still start; use connect_scope to retry.").ConfigureAwait(false);
            }
        }
        else
        {
            await Console.Error.WriteLineAsync("[hantek-dso-mcp] Started without a scope connection. Call connect_scope (deviceId 'auto' or 'simulator'). MCP is on stdio.");
        }

        HostApplicationBuilder builder = Host.CreateApplicationBuilder([]);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(scope);
        builder.Services.AddSingleton(activity);
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "hantek-dso",
                    Version = "1.0.0",
                };
                options.ServerInstructions =
                    "Controls a Hantek DSO5000-series oscilloscope (DSO5072P and siblings) over USB, or a built-in DSO5072P simulator. " +
                    "Start with scope_status; call connect_scope(deviceId='auto') for real USB hardware (rear USB-B device port, VID 049F PID 505A) " +
                    "or connect_scope(deviceId='simulator') to exercise the workflow without hardware. " +
                    "Use get_settings and capture_waveform for measurements, scope_control for run/stop/single/autoset, and set_* tools for configuration. " +
                    "capture_waveform returns the on-screen record window only, not deep memory. Safe writes avoid unsafe firmware fields; timebase, trigger mode, " +
                    "acquire mode and memory depth are changed through simulated front-panel keys because direct writes are ignored or can crash the scope. " +
                    "Only one program can hold a real scope; if the WinUI app is already connected, use its in-app HTTP MCP endpoint instead of this stdio server.";
            })
            .WithStdioServerTransport()
            .WithTools<ScopeMcpTools>();

        using IHost host = builder.Build();
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static void PrintHelp()
    {
        Console.Error.WriteLine("""
            hantek-dso-mcp — Hantek DSO5000-series oscilloscope MCP server

            Usage:
              hantek-dso-mcp mcp [--device auto|simulator|<id>]   Run MCP over stdio (default command)
              hantek-dso-mcp devices                              List USB/simulator devices as JSON
              hantek-dso-mcp probe [--device simulator]           Connect, capture a sample and a screenshot

            Notes:
              stdout is reserved for MCP JSON-RPC in 'mcp' mode; diagnostics go to stderr.
              For the WinUI app's in-process HTTP MCP server, run HantekDso.App instead.
            """);
    }
}
