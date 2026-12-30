using System.Net.Sockets;
using HantekDso.Core.Services;
using HantekDso.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HantekDso.App.Services;

/// <summary>
/// Hosts the MCP Streamable HTTP endpoint inside the WinUI process. The endpoint is bound to
/// loopback only and calls the same ScopeService as the app's pages, so MCP activity is visible
/// in the UI and requires no second connection or bridge process.
/// </summary>
public sealed class McpHttpServer : IAsyncDisposable
{
    public const int DefaultPort = 5057;
    private readonly ScopeService _scope;
    private readonly McpActivitySink _activity;
    private WebApplication? _app;

    public McpHttpServer(ScopeService scope, McpActivitySink activity)
    {
        _scope = scope;
        _activity = activity;
    }

    public int Port { get; private set; } = DefaultPort;
    public string Url => $"http://127.0.0.1:{Port}/mcp";
    public bool Running { get; private set; }
    public string? LastError { get; private set; }

    public async Task StartAsync(int preferredPort, bool allowPortFallback = true, CancellationToken cancellationToken = default)
    {
        if (Running)
        {
            return;
        }

        int startPort = preferredPort is > 0 and <= 65535 ? preferredPort : DefaultPort;
        LastError = null;
        Exception? lastException = null;
        int attempts = allowPortFallback ? 11 : 1;
        for (int offset = 0; offset < attempts; offset++)
        {
            int candidate = startPort + offset;
            if (candidate > 65535)
            {
                break;
            }

            try
            {
                await StartOnPortAsync(candidate, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (allowPortFallback && IsPortBindFailure(ex) && offset < attempts - 1)
            {
                lastException = ex;
                AppLog.Write($"MCP port {candidate} unavailable: {ex.Message}");
            }
            catch (Exception ex)
            {
                lastException = ex;
                break;
            }
        }

        LastError = lastException?.Message ?? "MCP server failed to start.";
        Running = false;
        _app = null;
        AppLog.Write("MCP server failed to start: " + lastException);
        throw lastException ?? new InvalidOperationException(LastError);
    }

    private async Task StartOnPortAsync(int port, CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "HantekDso.App",
            ContentRootPath = AppContext.BaseDirectory,
            Args = [],
        });

        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.ListenLocalhost(port);
        });

        builder.Services.AddSingleton(_scope);
        builder.Services.AddSingleton(_activity);
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "hantek-dso",
                    Version = "1.0.0",
                };
                options.ServerInstructions =
                    "Controls a Hantek DSO5000-series oscilloscope (DSO5072P and siblings) over USB, or the app's built-in DSO5072P simulator. " +
                    "Start with scope_status. If disconnected, call connect_scope with deviceId='auto' for real USB hardware (rear USB-B device port, VID 049F PID 505A) " +
                    "or deviceId='simulator' to exercise the workflow without hardware. " +
                    "get_settings and capture_waveform return calibrated values and measurements; scope_control handles run/stop/single/autoset/force/50%; " +
                    "set_channel, set_trigger, set_timebase and set_acquisition configure the instrument; get_screenshot returns the physical display as PNG; " +
                    "press_key reaches remaining front-panel keys. capture_waveform returns only the on-screen record window, not deep memory. " +
                    "Settings writes are restricted to fields verified safe; timebase, trigger mode, acquire mode and memory depth are changed through key presses " +
                    "because direct writes are ignored or can crash the scope. The app and MCP share one scope connection; only one program can hold the real hardware.";
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<ScopeMcpTools>();

        WebApplication app = builder.Build();
        app.MapGet("/", () => Results.Json(new
        {
            name = "Hantek DSO MCP",
            transport = "streamable-http",
            mcp = "/mcp",
            status = "ok",
            connected = _scope.IsConnected,
            simulated = _scope.Connection?.IsSimulated ?? false,
        }));
        app.MapMcp("/mcp");

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _app = app;
        Port = port;
        Running = true;
        LastError = null;
        AppLog.Write($"MCP HTTP server listening at {Url}.");
    }

    public async Task StopAsync()
    {
        WebApplication? app = _app;
        _app = null;
        Running = false;
        if (app is null)
        {
            return;
        }

        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            await app.StopAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort shutdown.
        }

        try
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best effort disposal.
        }

        AppLog.Write("MCP HTTP server stopped.");
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private static bool IsPortBindFailure(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket &&
                socket.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                return true;
            }

            if (current.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("Failed to bind", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("AddressInUse", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
