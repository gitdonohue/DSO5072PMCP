using System.Collections.ObjectModel;
using HantekDso.Core.Models;
using HantekDso.Core.Services;
using HantekDso.Core.Transport;
using HantekDso.Mcp;
using Microsoft.UI.Dispatching;

namespace HantekDso.App.Services;

/// <summary>
/// Owns the app-wide ScopeService and in-process MCP HTTP server, and marshals service and MCP
/// notifications onto the WinUI dispatcher. MainWindow binds to one AppHost.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly int _preferredPort;
    private readonly bool _allowPortFallback;
    private readonly bool _startSimulator;
    private bool _disposed;

    public AppHost(DispatcherQueue dispatcher, int preferredPort, bool allowPortFallback, bool startSimulator)
    {
        _dispatcher = dispatcher;
        _preferredPort = preferredPort;
        _allowPortFallback = allowPortFallback;
        _startSimulator = startSimulator;
        Scope = new ScopeService();
        Mcp = new McpHttpServer(Scope, McpActivity);

        Scope.StateChanged += (_, _) => _dispatcher.TryEnqueue(() => ScopeChanged?.Invoke(this, EventArgs.Empty));
        Scope.ActivityLogged += (_, entry) => _dispatcher.TryEnqueue(() => AddActivityItem(entry));
        McpActivity.Reported += OnMcpToolActivity;
    }

    public ScopeService Scope { get; }
    public McpActivitySink McpActivity { get; } = new();
    public McpHttpServer Mcp { get; }
    public ObservableCollection<ActivityItem> Activity { get; } = [];

    public event EventHandler? ScopeChanged;
    public event EventHandler? McpChanged;

    public async Task StartAsync()
    {
        try
        {
            await Mcp.StartAsync(_preferredPort, _allowPortFallback).ConfigureAwait(false);
            Scope.AddActivity("Host", "success", $"MCP server listening at {Mcp.Url}");
        }
        catch (Exception ex)
        {
            Scope.AddActivity("Host", "error", "MCP server failed to start", ex.Message);
        }

        RaiseMcpChanged();

        try
        {
            if (_startSimulator)
            {
                await Scope.ConnectAsync(ScopeDeviceCatalog.SimulatorId).ConfigureAwait(false);
            }
            else
            {
                bool realUsbPresent = await Task.Run(() => Scope.DiscoverDevices().Any(d => !d.IsSimulated)).ConfigureAwait(false);
                if (realUsbPresent)
                {
                    await Scope.ConnectAsync(ScopeDeviceCatalog.AutoId).ConfigureAwait(false);
                }
                else
                {
                    Scope.AddActivity("Host", "info", "No USB oscilloscope detected", "Power the scope on and connect its rear USB-B port, or select Simulator and press Connect.");
                }
            }
        }
        catch (Exception ex)
        {
            Scope.AddActivity("Host", "warn", "Automatic connection failed", ex.Message);
        }
    }

    public async Task StartMcpAsync()
    {
        if (Mcp.Running)
        {
            return;
        }

        try
        {
            await Mcp.StartAsync(Mcp.Port, allowPortFallback: true).ConfigureAwait(false);
            Scope.AddActivity("Host", "success", $"MCP server listening at {Mcp.Url}");
        }
        catch (Exception ex)
        {
            Scope.AddActivity("Host", "error", "MCP server failed to start", ex.Message);
        }

        RaiseMcpChanged();
    }

    public async Task StopMcpAsync()
    {
        if (!Mcp.Running)
        {
            return;
        }

        await Mcp.StopAsync().ConfigureAwait(false);
        Scope.AddActivity("Host", "info", "MCP server stopped.");
        RaiseMcpChanged();
    }

    public void ClearActivity() => _dispatcher.TryEnqueue(() => Activity.Clear());

    private void OnMcpToolActivity(object? sender, McpToolActivity activity)
    {
        string message = activity.Ok
            ? $"MCP tool {activity.Tool} completed"
            : $"MCP tool {activity.Tool} failed";
        string detail = activity.Ok
            ? $"{activity.DurationMs} ms"
            : $"{activity.DurationMs} ms · {activity.Error}";
        Scope.AddActivity("MCP", activity.Ok ? "success" : "error", message, detail);
    }

    private void AddActivityItem(ActivityEntry entry)
    {
        Activity.Insert(0, new ActivityItem(entry));
        while (Activity.Count > 200)
        {
            Activity.RemoveAt(Activity.Count - 1);
        }
    }

    private void RaiseMcpChanged() => _dispatcher.TryEnqueue(() => McpChanged?.Invoke(this, EventArgs.Empty));

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            await Mcp.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best effort shutdown.
        }

        try
        {
            await Scope.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best effort shutdown.
        }
    }
}
