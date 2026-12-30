using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using HantekDso.App.Controls;
using HantekDso.App.Services;
using HantekDso.Core.Models;
using HantekDso.Core.Protocol;
using HantekDso.Core.Services;
using HantekDso.Core.Settings;
using HantekDso.Core.Transport;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.UI;

namespace HantekDso.App;

public sealed record DeviceOption(string Id, string Display, string Detail, bool IsSimulated);

public sealed partial class MainWindow : Window
{
    private static readonly string[] DepthNames = ["4K", "20K", "40K"];

    private readonly AppHost _host;
    private readonly DispatcherQueueTimer _pollTimer;
    private readonly SolidColorBrush _textMutedBrush = new(Color.FromArgb(255, 111, 129, 155));
    private readonly SolidColorBrush _successBrush = new(Color.FromArgb(255, 52, 211, 153));
    private readonly SolidColorBrush _warningBrush = new(Color.FromArgb(255, 251, 191, 36));
    private readonly SolidColorBrush _dangerBrush = new(Color.FromArgb(255, 248, 113, 113));
    private readonly SolidColorBrush _accentBrush = new(Color.FromArgb(255, 56, 189, 248));

    private bool _updatingUi;
    private bool _actionBusy;
    private bool _polling;
    private bool _exitReady;
    private bool _shutdownStarted;
    private bool _metricChannelExplicit;
    private int _metricChannel = 1;
    private int _ch1ScaleProbe = -1;
    private int _ch2ScaleProbe = -1;
    private WaveformSnapshot? _shownPlotSnapshot;
    private Screenshot? _shownScreenshot;
    private FullBufferSnapshot? _shownFullBuffer;
    private FullBufferSnapshot? _overviewFullBuffer;
    private FullBufferSnapshot? _shownSliceFull;
    private WaveformSnapshot? _shownSlice;
    private int _shownSliceStart = -1;
    private int _shownSlicePointCount;
    private int _fullViewStart;
    private int _fullViewPointCount;
    private bool _browsingFullBuffer;
    private bool _fullCaptureInFlight;
    private int _autoFullCaptureDepth = -1;
    private int _lastUiDepth = -1;
    private DateTimeOffset _lastDepthChangeAt = DateTimeOffset.MinValue;
    private IReadOnlyList<DeviceOption> _deviceOptions = [];

    public MainWindow()
    {
        _host = App.Host;
        InitializeComponent();
        ConfigureWindow();
        BufferOverviewControl.ViewChanged += BufferOverview_ViewChanged;
        BufferOverviewControl.ResetRequested += BufferOverview_ResetRequested;
        RootGrid.Loaded += (_, _) => ApplyInitialWindowBounds();
        // A ScrollViewer measures its content with infinite width when horizontal scrolling is enabled,
        // which lets the centre star column grow past the viewport. Pin the content to the viewport
        // width (with a sane minimum, allowing horizontal scrolling on narrow windows).
        BodyScroll.SizeChanged += (_, e) => UpdateBodyWidth(e.NewSize.Width);

        ActivityList.ItemsSource = _host.Activity;
        _host.ScopeChanged += (_, _) => SyncUiFromState();
        _host.McpChanged += (_, _) => SyncMcpUi();

        PopulateStaticControls();

        _pollTimer = DispatcherQueue.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(1.0);
        _pollTimer.Tick += PollTimer_Tick;

        SyncMcpUi();
        SyncUiFromState();
    }

    public async Task InitializeAsync()
    {
        try
        {
            await _host.StartAsync();
            await RefreshDevicesCoreAsync();
            SyncMcpUi();
            SyncUiFromState();
            if (_host.Scope.IsConnected)
            {
                await CaptureInitialAsync();
            }

            _pollTimer.Start();
        }
        catch (Exception ex)
        {
            AppLog.Write("Initialization failed: " + ex);
            ShowMessage(InfoBarSeverity.Error, "Startup failed", ex.Message);
        }
    }

    private void ConfigureWindow()
    {
        Title = "Hantek DSO5000 Scope";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        try
        {
            string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icon))
            {
                AppWindow.SetIcon(icon);
            }

            // The app is always dark; give the system caption buttons explicit light glyphs on a
            // transparent background so they stay visible over the custom title bar.
            AppWindow.TitleBar.ButtonBackgroundColor = Color.FromArgb(0, 0, 0, 0);
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Color.FromArgb(0, 0, 0, 0);
            AppWindow.TitleBar.ButtonForegroundColor = Color.FromArgb(255, 226, 232, 240);
            AppWindow.TitleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 111, 129, 155);
            AppWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(255, 30, 41, 59);
            AppWindow.TitleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 241, 245, 249);
            AppWindow.TitleBar.ButtonPressedBackgroundColor = Color.FromArgb(255, 51, 65, 85);
            AppWindow.TitleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 255, 255, 255);
            AppWindow.Closing += OnAppWindowClosing;
        }
        catch (Exception ex)
        {
            AppLog.Write("Window configuration warning: " + ex.Message);
        }
    }

    private void ApplyInitialWindowBounds()
    {
        try
        {
            // AppWindow sizes are physical pixels; scale the 1440x940 DIP design to the monitor DPI
            // and clamp it to the work area so the window is centred and never opens off-screen.
            // XamlRoot.RasterizationScale is reliable once the visual tree is loaded.
            double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0)
            {
                scale = 1.0;
            }

            DisplayArea display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            RectInt32 work = display.WorkArea;
            int width = Math.Min((int)Math.Round(1460 * scale), Math.Max(900, work.Width - 24));
            int height = Math.Min((int)Math.Round(960 * scale), Math.Max(640, work.Height - 24));
            int x = work.X + Math.Max(0, (work.Width - width) / 2);
            int y = work.Y + Math.Max(0, (work.Height - height) / 2);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        catch (Exception ex)
        {
            AppLog.Write("Window sizing warning: " + ex.Message);
        }
    }

    private void UpdateBodyWidth(double viewportWidth)
    {
        if (viewportWidth <= 0)
        {
            return;
        }

        ContentRoot.Width = Math.Max(1180, viewportWidth - 32);
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exitReady)
        {
            return;
        }

        args.Cancel = true;
        if (_shutdownStarted)
        {
            return;
        }

        _shutdownStarted = true;
        _pollTimer.Stop();
        try
        {
            await App.CurrentApp.ShutdownAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Shutdown failed: " + ex.Message);
        }

        _exitReady = true;
        try
        {
            Close();
        }
        catch
        {
            Application.Current.Exit();
        }
    }

    private void PopulateStaticControls()
    {
        Ch1ProbeCombo.ItemsSource = new[] { "1×", "10×", "100×", "1000×" };
        Ch2ProbeCombo.ItemsSource = new[] { "1×", "10×", "100×", "1000×" };
        Ch1CouplingCombo.ItemsSource = ScopeTables.Coupling;
        Ch2CouplingCombo.ItemsSource = ScopeTables.Coupling;

        TriggerModeCombo.ItemsSource = ScopeTables.TriggerModes;
        TriggerSourceCombo.ItemsSource = ScopeTables.TriggerSources;
        TriggerTypeCombo.ItemsSource = ScopeTables.TriggerTypes;
        TriggerSlopeCombo.ItemsSource = ScopeTables.EdgeSlopes;
        TriggerCouplingCombo.ItemsSource = ScopeTables.TriggerCouplings;

        TimebaseCombo.ItemsSource = ScopeTables.TimebaseSecondsPerDiv
            .Select((_, index) => ScopeFormat.Timebase(index))
            .ToArray();
        AcquireModeCombo.ItemsSource = ScopeTables.AcquireModes;
        AveragesCombo.ItemsSource = ScopeTables.Averages.Select(a => $"{a}×").ToArray();
        DepthCombo.ItemsSource = DepthNames;

        KeysCombo.ItemsSource = ScopeKeys.All.Select(k => $"{k.Name}  —  {k.Description}").ToArray();
        KeysCombo.SelectedIndex = 0;
        KeyDescriptionText.Text = ScopeKeys.All.Count > 0
            ? $"{ScopeKeys.All[0].Name}: {ScopeKeys.All[0].Description}"
            : string.Empty;
    }

    // ---- connection and device list --------------------------------------

    private async Task RefreshDevicesCoreAsync()
    {
        RefreshDevicesButton.IsEnabled = false;
        try
        {
            string? previousId = (DeviceCombo.SelectedItem as DeviceOption)?.Id;
            IReadOnlyList<ScopeDeviceInfo> devices = await Task.Run(() => _host.Scope.DiscoverDevices());

            List<DeviceOption> options =
            [
                new DeviceOption(ScopeDeviceCatalog.AutoId, "Auto-detect USB", "First real Hantek scope on USB", false),
            ];
            foreach (ScopeDeviceInfo device in devices.Where(d => !d.IsSimulated))
            {
                string display = device.Id.StartsWith("dstusb", StringComparison.OrdinalIgnoreCase)
                    ? "USB · Hantek driver (dstusb)"
                    : "USB · WinUSB device";
                options.Add(new DeviceOption(device.Id, display, device.Detail, false));
            }

            options.Add(new DeviceOption(ScopeDeviceCatalog.SimulatorId, "Simulator · DSO5072P", "Synthetic signals, no hardware required", true));
            _deviceOptions = options;
            DeviceCombo.ItemsSource = options;

            DeviceOption? selected = options.FirstOrDefault(o => previousId is not null && o.Id.Equals(previousId, StringComparison.OrdinalIgnoreCase));
            if (selected is null)
            {
                bool realPresent = options.Any(o => !o.IsSimulated && o.Id != ScopeDeviceCatalog.AutoId);
                selected = realPresent
                    ? options[0] // Auto-detect USB
                    : options.First(o => o.IsSimulated);
            }

            DeviceCombo.SelectedItem = selected;
        }
        finally
        {
            RefreshDevicesButton.IsEnabled = true;
        }
    }

    private async void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_actionBusy)
        {
            return;
        }

        await RefreshDevicesCoreAsync();
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_actionBusy)
        {
            return;
        }

        if (_host.Scope.IsConnected)
        {
            await RunUiActionAsync(async () =>
            {
                await _host.Scope.DisconnectAsync();
                _shownPlotSnapshot = null;
                _shownScreenshot = null;
                _shownFullBuffer = null;
                _overviewFullBuffer = null;
                _shownSlice = null;
                _shownSliceFull = null;
                _browsingFullBuffer = false;
                _autoFullCaptureDepth = -1;
                _lastUiDepth = -1;
                _lastDepthChangeAt = DateTimeOffset.MinValue;
            });
            return;
        }

        DeviceOption? option = DeviceCombo.SelectedItem as DeviceOption;
        string deviceId = option?.Id ?? ScopeDeviceCatalog.AutoId;
        MessageBar.IsOpen = false;
        await RunUiActionAsync(async () =>
        {
            await _host.Scope.ConnectAsync(deviceId);
            await CaptureAfterConnectCoreAsync();
        });
    }

    private async Task CaptureAfterConnectCoreAsync()
    {
        await Task.Yield();
        await CaptureInitialAsync();
    }

    private async Task CaptureInitialAsync()
    {
        _actionBusy = true;
        BusyRing.IsActive = true;
        try
        {
            try
            {
                WaveformSnapshot snapshot = await _host.Scope.CaptureWaveformAsync(DsoCommands.SourceAll, allowScreenFallback: true, timeoutSeconds: 15, origin: "ui");
                if (snapshot.Approximate)
                {
                    ShowMessage(InfoBarSeverity.Warning, "Screen trace fallback", "The scope refused waveform data (stopped acquisition), so the plot shows an approximate trace extracted from its screen.");
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Initial waveform capture failed: " + ex.Message);
                ShowMessage(InfoBarSeverity.Warning, "No waveform yet", ex.Message);
            }

            try
            {
                await _host.Scope.ReadScreenshotAsync();
            }
            catch (Exception ex)
            {
                AppLog.Write("Initial screenshot failed: " + ex.Message);
            }

            ScopeSettings? initialSettings = _host.Scope.CurrentSettings;
            if (initialSettings is not null && initialSettings.StoreDepthValue > 0)
            {
                await CaptureFullBufferUiCoreAsync();
            }
        }
        finally
        {
            _actionBusy = false;
            BusyRing.IsActive = false;
            SyncMcpUi();
            SyncUiFromState();
        }
    }

    // ---- MCP card ---------------------------------------------------------

    private void SyncMcpUi()
    {
        McpHttpServer mcp = _host.Mcp;
        bool running = mcp.Running;
        Brush dot = running ? _successBrush : _warningBrush;
        McpDot.Fill = dot;
        TitleMcpDot.Fill = dot;
        McpStatusText.Text = running ? $"Running · :{mcp.Port}" : (mcp.LastError is null ? "Stopped" : "Stopped · error");
        McpStatusText.Foreground = running ? _successBrush : _warningBrush;
        TitleMcpText.Text = running ? $"MCP :{mcp.Port}" : "MCP off";
        McpUrlText.Text = mcp.Url;
        McpToggleButton.Content = running ? "Stop server" : "Start server";
        McpCopyConfigButton.IsEnabled = running;
        McpCopyUrlButton.IsEnabled = running;
        if (string.IsNullOrWhiteSpace(mcp.LastError))
        {
            McpErrorText.Visibility = Visibility.Collapsed;
            McpErrorText.Text = string.Empty;
        }
        else
        {
            McpErrorText.Visibility = Visibility.Visible;
            McpErrorText.Text = mcp.LastError;
        }
    }

    /// <summary>
    /// Copies text to the Windows clipboard without letting a transient clipboard lock crash the
    /// app. OpenClipboard can fail with 0x800401D0 when another process (clipboard history,
    /// password manager, remote desktop, browser, etc.) is using the clipboard; retry briefly and
    /// surface an InfoBar instead of throwing out of the click handler.
    /// </summary>
    private bool TryCopyText(string text)
    {
        Exception? lastError = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                DataPackage package = new();
                package.SetText(text);
                Clipboard.SetContent(package);
                try
                {
                    Clipboard.Flush();
                }
                catch (Exception flushError)
                {
                    // Content is already on the clipboard; flushing only keeps it after exit.
                    AppLog.Write($"Clipboard.Flush warning (ignored): {flushError.Message}");
                }

                return true;
            }
            catch (Exception ex)
            {
                lastError = ex;
                AppLog.Write($"Clipboard copy attempt {attempt + 1} failed: {ex.Message}");
                if (attempt < 2)
                {
                    Thread.Sleep(60);
                }
            }
        }

        ShowMessage(InfoBarSeverity.Error, "Clipboard unavailable", "Windows did not allow access to the clipboard. Please try copying again. " + lastError?.Message);
        return false;
    }

    private void McpCopyUrlButton_Click(object sender, RoutedEventArgs e)
    {
        if (TryCopyText(_host.Mcp.Url))
        {
            ShowMessage(InfoBarSeverity.Success, "MCP URL copied", _host.Mcp.Url);
        }
    }

    private void McpCopyConfigButton_Click(object sender, RoutedEventArgs e)
    {
        string config = $$"""
            {
              "mcpServers": {
                "hantek-dso": {
                  "type": "http",
                  "url": "{{_host.Mcp.Url}}"
                }
              }
            }
            """;
        if (TryCopyText(config))
        {
            ShowMessage(InfoBarSeverity.Success, "MCP config copied", "Paste this JSON into your MCP client's server configuration.");
        }
    }

    private async void McpToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_actionBusy)
        {
            return;
        }

        McpToggleButton.IsEnabled = false;
        try
        {
            if (_host.Mcp.Running)
            {
                await _host.StopMcpAsync();
            }
            else
            {
                await _host.StartMcpAsync();
            }
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, "MCP server", ex.Message);
        }
        finally
        {
            McpToggleButton.IsEnabled = true;
            SyncMcpUi();
        }
    }

    // ---- quick controls and capture --------------------------------------

    private async void RunStopButton_Click(object sender, RoutedEventArgs e)
    {
        bool stopped = _host.Scope.CurrentSettings?.IsStopped ?? true;
        await RunUiActionAsync(() => _host.Scope.ControlAsync(stopped ? "run" : "stop"));
    }

    private async void SingleButton_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(async () =>
        {
            ControlResult result = await _host.Scope.ControlAsync("single", waitForStopMs: 8000);
            if (!result.Stopped)
            {
                ShowMessage(InfoBarSeverity.Warning, "Single capture", result.Message);
                return;
            }

            try
            {
                WaveformSnapshot snapshot = await _host.Scope.CaptureWaveformAsync(DsoCommands.SourceAll, allowScreenFallback: true, timeoutSeconds: 15, origin: "ui-single");
                if (!snapshot.Approximate)
                {
                    await _host.Scope.ReadScreenshotAsync();
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Post-single capture failed: " + ex.Message);
                ShowMessage(InfoBarSeverity.Warning, "Single capture", "The scope stopped, but the waveform could not be captured: " + ex.Message);
            }
        });
    }

    private async void AutosetButton_Click(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync(() => _host.Scope.ControlAsync("autoset"));

    private async void ForceButton_Click(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync(() => _host.Scope.ControlAsync("force_trigger"));

    private async void Trigger50Button_Click(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync(() => _host.Scope.ControlAsync("trigger_50"));

    private async void CaptureScreenButton_Click(object sender, RoutedEventArgs e) => await CaptureScreenAsync();

    private async void RefreshScreenButton_Click(object sender, RoutedEventArgs e) => await CaptureScreenAsync();

    private async Task CaptureScreenAsync()
    {
        ScreenProgress.IsActive = true;
        try
        {
            await RunUiActionAsync(() => _host.Scope.ReadScreenshotAsync());
        }
        finally
        {
            ScreenProgress.IsActive = false;
        }
    }

    private async void RefreshWaveformButton_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(async () =>
        {
            WaveformSnapshot snapshot = await _host.Scope.CaptureWaveformAsync(DsoCommands.SourceAll, allowScreenFallback: true, timeoutSeconds: 15, origin: "ui");
            if (snapshot.Approximate)
            {
                ShowMessage(InfoBarSeverity.Warning, "Screen trace fallback", "The scope refused waveform data (stopped acquisition), so the plot shows an approximate trace extracted from its screen.");
            }
        });
    }

    private async void FullBufferButton_Click(object sender, RoutedEventArgs e)
    {
        if (_actionBusy)
        {
            return;
        }

        await RunUiActionAsync(CaptureFullBufferUiCoreAsync);
    }

    private async Task CaptureFullBufferUiCoreAsync()
    {
        _autoFullCaptureDepth = _host.Scope.CurrentSettings?.StoreDepthValue ?? -1;
        _fullCaptureInFlight = true;
        SyncUiFromState();
        try
        {
            await _host.Scope.CaptureFullBufferAsync("ui");
        }
        catch (Exception ex)
        {
            AppLog.Write("Full-buffer capture failed: " + ex);
            _host.Scope.AddActivity("UI", "error", "Full-buffer capture failed", ex.Message);
            ShowMessage(InfoBarSeverity.Warning, "Full buffer", ex.Message);
        }
        finally
        {
            _fullCaptureInFlight = false;
        }
    }

    private void MaybeAutoCaptureFullBuffer()
    {
        if (_actionBusy || _fullCaptureInFlight || !_host.Scope.IsConnected)
        {
            return;
        }

        ScopeSettings? settings = _host.Scope.CurrentSettings;
        if (settings is null || settings.StoreDepthValue <= 0)
        {
            return;
        }

        FullBufferSnapshot? full = _host.Scope.LastFullBuffer;
        bool freshForDepth = full is not null
            && full.Settings.StoreDepthValue == settings.StoreDepthValue
            && full.Timestamp >= _lastDepthChangeAt;
        if (freshForDepth || _autoFullCaptureDepth == settings.StoreDepthValue)
        {
            return;
        }

        _autoFullCaptureDepth = settings.StoreDepthValue;
        _ = RunUiActionAsync(CaptureFullBufferUiCoreAsync);
    }

    private void BufferOverview_ViewChanged(object? sender, ViewWindowChangedEventArgs e)
    {
        FullBufferSnapshot? full = _overviewFullBuffer;
        if (full is null || full.RecordPoints <= 0)
        {
            return;
        }

        int pointCount = Math.Clamp((int)Math.Round(e.Span * full.RecordPoints), 2, full.RecordPoints);
        int start = Math.Clamp((int)Math.Round(e.Start * full.RecordPoints), 0, full.RecordPoints - pointCount);
        if (start == _fullViewStart && pointCount == _fullViewPointCount && _browsingFullBuffer)
        {
            return;
        }

        _fullViewStart = start;
        _fullViewPointCount = pointCount;
        _browsingFullBuffer = true;
        SyncUiFromState();
    }

    private void BufferOverview_ResetRequested(object? sender, EventArgs e)
    {
        FullBufferSnapshot? full = _overviewFullBuffer;
        if (full is null)
        {
            return;
        }

        _fullViewStart = full.WindowStartIndex;
        _fullViewPointCount = full.WindowPointCount;
        _browsingFullBuffer = false;
        SyncUiFromState();
    }

    private void ExportCsvButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = _host.Scope.ExportLastWaveformCsv();
            if (path is null)
            {
                ShowMessage(InfoBarSeverity.Warning, "Nothing to export", "Capture a waveform first.");
                return;
            }

            ShowMessage(InfoBarSeverity.Success, "Waveform exported", path);
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, "Export failed", ex.Message);
        }
    }

    private async void PollTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_polling || _actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        _polling = true;
        try
        {
            await _host.Scope.PollAsync();
            MaybeAutoCaptureFullBuffer();
        }
        catch (Exception ex)
        {
            AppLog.Write("Poll failed: " + ex.Message);
        }
        finally
        {
            _polling = false;
        }
    }

    private void MetricChannelButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton button && button.Tag is string tag && int.TryParse(tag, out int channel))
        {
            _metricChannel = channel == 2 ? 2 : 1;
            _metricChannelExplicit = true;
            SyncUiFromState();
        }
    }

    private void ClearActivityButton_Click(object sender, RoutedEventArgs e) => _host.ClearActivity();

    // ---- settings: shared UI action wrapper ------------------------------

    private async Task RunUiActionAsync(Func<Task> action)
    {
        if (_actionBusy)
        {
            return;
        }

        _actionBusy = true;
        BusyRing.IsActive = true;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            AppLog.Write("UI action failed: " + ex);
            _host.Scope.AddActivity("UI", "error", "Action failed", ex.Message);
            ShowMessage(InfoBarSeverity.Error, "Operation failed", ex.Message);
        }
        finally
        {
            _actionBusy = false;
            BusyRing.IsActive = false;
            SyncMcpUi();
            SyncUiFromState();
        }
    }

    private void ShowMessage(InfoBarSeverity severity, string title, string message)
    {
        MessageBar.Severity = severity;
        MessageBar.Title = title;
        MessageBar.Message = message;
        MessageBar.IsOpen = true;
    }

    // ---- right-panel tabs -------------------------------------------------

    private void ControlTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.Tag is string tag)
        {
            ShowControlTab(tag);
        }
    }

    private void ShowControlTab(string tag)
    {
        _updatingUi = true;
        TabChannelsButton.IsChecked = tag == "channels";
        TabTriggerButton.IsChecked = tag == "trigger";
        TabAcquireButton.IsChecked = tag == "acquire";
        TabKeysButton.IsChecked = tag == "keys";
        ChannelsPanel.Visibility = tag == "channels" ? Visibility.Visible : Visibility.Collapsed;
        TriggerPanel.Visibility = tag == "trigger" ? Visibility.Visible : Visibility.Collapsed;
        AcquirePanel.Visibility = tag == "acquire" ? Visibility.Visible : Visibility.Collapsed;
        KeysPanel.Visibility = tag == "keys" ? Visibility.Visible : Visibility.Collapsed;
        _updatingUi = false;
    }

    // ---- channels tab -----------------------------------------------------

    private async void Ch1EnabledToggle_Toggled(object sender, RoutedEventArgs e) => await OnChannelEnabledToggledAsync(1);

    private async void Ch2EnabledToggle_Toggled(object sender, RoutedEventArgs e) => await OnChannelEnabledToggledAsync(2);

    private async Task OnChannelEnabledToggledAsync(int channel)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        bool enabled = channel == 1 ? Ch1EnabledToggle.IsOn : Ch2EnabledToggle.IsOn;
        if (_host.Scope.CurrentSettings is { } current && current.ChannelEnabled(channel) == enabled)
        {
            return;
        }

        await RunUiActionAsync(() => _host.Scope.SetChannelAsync(channel, new ChannelUpdate(Enabled: enabled)));
    }

    private async void Ch1ScaleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => await OnScaleChangedAsync(1);

    private async void Ch2ScaleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => await OnScaleChangedAsync(2);

    private async Task OnScaleChangedAsync(int channel)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        ComboBox combo = channel == 1 ? Ch1ScaleCombo : Ch2ScaleCombo;
        ScopeSettings? current = _host.Scope.CurrentSettings;
        int index = combo.SelectedIndex;
        if (current is null || index < ScopeTables.MinVoltsPerDivIndex || index >= ScopeTables.VoltsPerDiv.Length)
        {
            return;
        }

        if (index == current.VoltsPerDivIndex(channel))
        {
            return;
        }

        double target = ScopeTables.VoltsPerDiv[index] * current.ProbeFactor(channel);
        await RunUiActionAsync(() => _host.Scope.SetChannelAsync(channel, new ChannelUpdate(VoltsPerDiv: target)));
    }

    private async void Ch1ProbeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => await OnProbeChangedAsync(1);

    private async void Ch2ProbeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => await OnProbeChangedAsync(2);

    private async Task OnProbeChangedAsync(int channel)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        ComboBox combo = channel == 1 ? Ch1ProbeCombo : Ch2ProbeCombo;
        ScopeSettings? current = _host.Scope.CurrentSettings;
        int index = combo.SelectedIndex;
        if (current is null || index < 0 || index >= ScopeTables.ProbeFactors.Length)
        {
            return;
        }

        if (index == current.ProbeIndex(channel))
        {
            return;
        }

        double factor = ScopeTables.ProbeFactors[index];
        await RunUiActionAsync(() => _host.Scope.SetChannelAsync(channel, new ChannelUpdate(ProbeFactor: factor)));
    }

    private async void Ch1CouplingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => await OnCouplingChangedAsync(1);

    private async void Ch2CouplingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => await OnCouplingChangedAsync(2);

    private async Task OnCouplingChangedAsync(int channel)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        ComboBox combo = channel == 1 ? Ch1CouplingCombo : Ch2CouplingCombo;
        ScopeSettings? current = _host.Scope.CurrentSettings;
        int index = combo.SelectedIndex;
        if (current is null || index < 0 || index >= ScopeTables.Coupling.Length || index == current.CouplingIndex(channel))
        {
            return;
        }

        await RunUiActionAsync(() => _host.Scope.SetChannelAsync(channel, new ChannelUpdate(Coupling: ScopeTables.Coupling[index])));
    }

    private async void Ch1BwCheck_Changed(object sender, RoutedEventArgs e) => await OnBandwidthLimitChangedAsync(1);

    private async void Ch2BwCheck_Changed(object sender, RoutedEventArgs e) => await OnBandwidthLimitChangedAsync(2);

    private async Task OnBandwidthLimitChangedAsync(int channel)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        bool enabled = (channel == 1 ? Ch1BwCheck.IsChecked : Ch2BwCheck.IsChecked) == true;
        if (_host.Scope.CurrentSettings is { } current && current.BandwidthLimit20MHz(channel) == enabled)
        {
            return;
        }

        await RunUiActionAsync(() => _host.Scope.SetChannelAsync(channel, new ChannelUpdate(BandwidthLimit20MHz: enabled)));
    }

    private async void Ch1OffsetMinus_Click(object sender, RoutedEventArgs e) => await StepOffsetAsync(1, -1);

    private async void Ch1OffsetPlus_Click(object sender, RoutedEventArgs e) => await StepOffsetAsync(1, 1);

    private async void Ch1OffsetZero_Click(object sender, RoutedEventArgs e) => await StepOffsetAsync(1, 0);

    private async void Ch2OffsetMinus_Click(object sender, RoutedEventArgs e) => await StepOffsetAsync(2, -1);

    private async void Ch2OffsetPlus_Click(object sender, RoutedEventArgs e) => await StepOffsetAsync(2, 1);

    private async void Ch2OffsetZero_Click(object sender, RoutedEventArgs e) => await StepOffsetAsync(2, 0);

    private async Task StepOffsetAsync(int channel, int direction)
    {
        if (_actionBusy || !_host.Scope.IsConnected || _host.Scope.CurrentSettings is not { } current)
        {
            return;
        }

        double step = current.VoltsPerDiv(channel);
        double target = direction == 0 ? 0 : current.OffsetVolts(channel) + direction * step;
        await RunUiActionAsync(() => _host.Scope.SetChannelAsync(channel, new ChannelUpdate(OffsetVolts: target)));
    }

    // ---- trigger tab ------------------------------------------------------

    private async void TriggerModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || TriggerModeCombo.SelectedIndex < 0)
        {
            return;
        }

        int index = TriggerModeCombo.SelectedIndex;
        if (_host.Scope.CurrentSettings?.TriggerModeIndex == index)
        {
            return;
        }

        string mode = ScopeTables.TriggerModes[index];
        await RunUiActionAsync(() => _host.Scope.SetTriggerAsync(new TriggerUpdate(Mode: mode)));
    }

    private async void TriggerSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || TriggerSourceCombo.SelectedIndex < 0)
        {
            return;
        }

        int index = TriggerSourceCombo.SelectedIndex;
        if (_host.Scope.CurrentSettings?.TriggerSourceIndex == index)
        {
            return;
        }

        string source = ScopeTables.TriggerSources[index];
        await RunUiActionAsync(() => _host.Scope.SetTriggerAsync(new TriggerUpdate(Source: source)));
    }

    private async void TriggerTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || TriggerTypeCombo.SelectedIndex < 0)
        {
            return;
        }

        int index = TriggerTypeCombo.SelectedIndex;
        if (_host.Scope.CurrentSettings?.TriggerTypeIndex == index)
        {
            return;
        }

        string type = ScopeTables.TriggerTypes[index];
        await RunUiActionAsync(() => _host.Scope.SetTriggerAsync(new TriggerUpdate(Type: type)));
    }

    private async void TriggerSlopeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || TriggerSlopeCombo.SelectedIndex < 0)
        {
            return;
        }

        int index = TriggerSlopeCombo.SelectedIndex;
        if (_host.Scope.CurrentSettings?.EdgeSlopeIndex == index)
        {
            return;
        }

        string slope = ScopeTables.EdgeSlopes[index];
        await RunUiActionAsync(() => _host.Scope.SetTriggerAsync(new TriggerUpdate(Slope: slope)));
    }

    private async void TriggerCouplingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || TriggerCouplingCombo.SelectedIndex < 0)
        {
            return;
        }

        int index = TriggerCouplingCombo.SelectedIndex;
        if (_host.Scope.CurrentSettings?.TriggerCouplingIndex == index)
        {
            return;
        }

        string coupling = ScopeTables.TriggerCouplings[index];
        await RunUiActionAsync(() => _host.Scope.SetTriggerAsync(new TriggerUpdate(Coupling: coupling)));
    }

    private async void TriggerLevelApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        double level = TriggerLevelBox.Value;
        if (double.IsNaN(level) || double.IsInfinity(level))
        {
            ShowMessage(InfoBarSeverity.Warning, "Trigger level", "Enter a valid voltage for the trigger level.");
            return;
        }

        if (_host.Scope.CurrentSettings?.TriggerChannel is null)
        {
            ShowMessage(InfoBarSeverity.Warning, "Trigger level", "Voltage trigger level applies only when the trigger source is CH1 or CH2.");
            return;
        }

        await RunUiActionAsync(() => _host.Scope.SetTriggerLevelVoltsAsync(level));
    }

    // ---- acquire tab ------------------------------------------------------

    private async void TimebaseCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || TimebaseCombo.SelectedIndex < 0)
        {
            return;
        }

        int index = TimebaseCombo.SelectedIndex;
        if (_host.Scope.CurrentSettings?.TimebaseIndex == index)
        {
            return;
        }

        await RunUiActionAsync(() => _host.Scope.SetTimebaseIndexAsync(index));
    }

    private async void AcquireModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || AcquireModeCombo.SelectedIndex < 0)
        {
            return;
        }

        int index = AcquireModeCombo.SelectedIndex;
        if (_host.Scope.CurrentSettings?.AcquireModeIndex == index)
        {
            return;
        }

        string mode = ScopeTables.AcquireModes[index];
        await RunUiActionAsync(() => _host.Scope.SetAcquisitionAsync(new AcquisitionUpdate(Mode: mode)));
    }

    private async void AveragesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || AveragesCombo.SelectedIndex < 0)
        {
            return;
        }

        ScopeSettings? current = _host.Scope.CurrentSettings;
        int index = AveragesCombo.SelectedIndex;
        if (current is null || current.AcquireModeIndex != 2 || current.AveragesIndex == index)
        {
            return;
        }

        int averages = ScopeTables.Averages[index];
        await RunUiActionAsync(() => _host.Scope.SetAcquisitionAsync(new AcquisitionUpdate(Averages: averages)));
    }

    private async void DepthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected || DepthCombo.SelectedIndex < 0)
        {
            return;
        }

        int depthIndex = DepthCombo.SelectedIndex;
        ScopeSettings? current = _host.Scope.CurrentSettings;
        if (current is null || depthIndex >= ScopeTables.StoreDepthValues.Length || current.StoreDepthValue == ScopeTables.StoreDepthValues[depthIndex])
        {
            return;
        }

        string depthName = DepthNames[depthIndex];
        await RunUiActionAsync(async () =>
        {
            ScopeSettings updated = await _host.Scope.SetAcquisitionAsync(new AcquisitionUpdate(MemoryDepth: depthName));
            if (updated.StoreDepthValue > 0 && updated.StoreDepthValue == ScopeTables.StoreDepthValues[depthIndex])
            {
                await CaptureFullBufferUiCoreAsync();
            }
        });
    }

    private async void MenuVisibleToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || _actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        bool visible = MenuVisibleToggle.IsOn;
        if (_host.Scope.CurrentSettings?.SideMenuVisible == visible)
        {
            return;
        }

        await RunUiActionAsync(() => _host.Scope.SetMenuVisibleAsync(visible));
    }

    // ---- keys tab ---------------------------------------------------------

    private void KeysCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int index = KeysCombo.SelectedIndex;
        if (index >= 0 && index < ScopeKeys.All.Count)
        {
            ScopeKey key = ScopeKeys.All[index];
            KeyDescriptionText.Text = $"{key.Name} (code {key.Code}): {key.Description}";
        }
    }

    private async void PressKeyButton_Click(object sender, RoutedEventArgs e)
    {
        int index = KeysCombo.SelectedIndex;
        if (index < 0 || index >= ScopeKeys.All.Count)
        {
            return;
        }

        await RunKeyPressAsync(ScopeKeys.All[index].Name);
    }

    private async void PresetKey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.Tag is string key)
        {
            await RunKeyPressAsync(key);
        }
    }

    private async Task RunKeyPressAsync(string key)
    {
        if (_actionBusy || !_host.Scope.IsConnected)
        {
            return;
        }

        await RunUiActionAsync(() => _host.Scope.PressKeyAsync(key));
    }

    // ---- state synchronisation -------------------------------------------

    private void SyncUiFromState()
    {
        if (_actionBusy)
        {
            // Keep the status area live while an action is in flight, but do not overwrite controls
            // the action is about to refresh in its finally block.
        }

        ScopeService scope = _host.Scope;
        ConnectionState state = scope.State;
        bool connected = scope.IsConnected;
        ScopeSettings? settings = scope.CurrentSettings;
        WaveformSnapshot? snapshot = scope.LastCapture;
        Screenshot? screenshot = scope.LastScreenshot;
        ConnectionInfo? connection = scope.Connection;

        _updatingUi = true;
        try
        {
            // Title bar pills.
            TitleConnectionDot.Fill = connected ? _successBrush : state == ConnectionState.Connecting ? _warningBrush : _textMutedBrush;
            TitleConnectionText.Text = connected
                ? (connection?.IsSimulated == true ? "Simulator" : "USB connected")
                : state == ConnectionState.Connecting ? "Connecting…" : "Disconnected";
            TitleConnectionText.Foreground = connected ? _successBrush : _textMutedBrush;

            // Connection card.
            ConnectionDot.Fill = connected ? _successBrush : state == ConnectionState.Connecting ? _warningBrush : _textMutedBrush;
            ConnectionTitleText.Text = connected
                ? connection?.DeviceName ?? "Connected"
                : state == ConnectionState.Connecting ? "Connecting…" : "Disconnected";
            ConnectionDetailText.Text = connected && connection is not null
                ? $"{connection.TransportName} · connected {connection.ConnectedAt:HH:mm:ss}"
                : "Rear USB-B device port · VID 049F / PID 505A";
            ConnectionGuidanceText.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
            SimNotice.Visibility = connected && connection?.IsSimulated == true ? Visibility.Visible : Visibility.Collapsed;

            ConnectButton.Content = connected ? "Disconnect" : state == ConnectionState.Connecting ? "Connecting…" : "Connect";
            ConnectButton.IsEnabled = state != ConnectionState.Connecting;
            DeviceCombo.IsEnabled = !connected && state != ConnectionState.Connecting;
            RefreshDevicesButton.IsEnabled = !connected && state != ConnectionState.Connecting;

            // Enabled states for controls.
            bool editable = connected && !_actionBusy;
            RunStopButton.Content = connected && settings?.IsStopped == true ? "Run" : "Stop";
            RunStopButton.IsEnabled = editable;
            SingleButton.IsEnabled = editable;
            AutosetButton.IsEnabled = editable;
            ForceButton.IsEnabled = editable;
            Trigger50Button.IsEnabled = editable;
            CaptureScreenButton.IsEnabled = editable;
            RefreshWaveformButton.IsEnabled = editable;
            RefreshScreenButton.IsEnabled = editable;
            ExportCsvButton.IsEnabled = editable && snapshot is not null && snapshot.Traces.Any(t => t.Channel is 1 or 2);
            ControlScroll.IsEnabled = editable;
            ControlHeaderSummary.Text = connected
                ? $"{connection?.DeviceName} · live edits use verified-safe fields"
                : state == ConnectionState.Connecting ? "Connecting to oscilloscope…" : "Connect a scope to edit settings";

            // Track depth changes so a full buffer from an older depth is never shown as current.
            if (connected && settings is not null)
            {
                if (_lastUiDepth != settings.StoreDepthValue)
                {
                    _lastUiDepth = settings.StoreDepthValue;
                    _lastDepthChangeAt = DateTimeOffset.Now;
                    _autoFullCaptureDepth = -1;
                    _browsingFullBuffer = false;
                }
            }
            else
            {
                _lastUiDepth = -1;
            }

            // Full-buffer overview strip (shown for 20K/40K when a capture matching the depth is available).
            FullBufferSnapshot? fullBuffer = scope.LastFullBuffer;
            if (!ReferenceEquals(_shownFullBuffer, fullBuffer))
            {
                _shownFullBuffer = fullBuffer;
                _shownSlice = null;
                _shownSliceFull = null;
                _shownSliceStart = -1;
                if (fullBuffer is not null)
                {
                    _fullViewStart = fullBuffer.WindowStartIndex;
                    _fullViewPointCount = fullBuffer.WindowPointCount;
                    _browsingFullBuffer = false;
                }
            }

            bool deepMemory = connected && settings is not null && settings.StoreDepthValue > 0;
            bool showOverview = deepMemory
                && fullBuffer is not null
                && fullBuffer.Settings.StoreDepthValue == settings!.StoreDepthValue
                && fullBuffer.Timestamp >= _lastDepthChangeAt;
            FullBufferSnapshot? overviewFull = showOverview ? fullBuffer : null;
            if (!ReferenceEquals(_overviewFullBuffer, overviewFull))
            {
                _overviewFullBuffer = overviewFull;
                if (overviewFull is null)
                {
                    _browsingFullBuffer = false;
                }
                else
                {
                    _fullViewStart = overviewFull.WindowStartIndex;
                    _fullViewPointCount = overviewFull.WindowPointCount;
                    _browsingFullBuffer = false;
                }

                BufferOverviewControl.SetFullBuffer(overviewFull, _fullViewStart, _fullViewPointCount);
            }
            else if (overviewFull is not null)
            {
                BufferOverviewControl.SetView(_fullViewStart, _fullViewPointCount);
            }

            BufferOverviewControl.Visibility = overviewFull is not null ? Visibility.Visible : Visibility.Collapsed;

            // Main plot: the live on-screen window, or the slice currently browsed in the full buffer.
            WaveformSnapshot? displayedSnapshot = snapshot;
            if (connected && snapshot is not null)
            {
                if (_browsingFullBuffer && overviewFull is not null)
                {
                    if (!ReferenceEquals(_shownSliceFull, overviewFull)
                        || _shownSliceStart != _fullViewStart
                        || _shownSlicePointCount != _fullViewPointCount
                        || _shownSlice is null)
                    {
                        _shownSlice = overviewFull.SliceToSnapshot(_fullViewStart, _fullViewPointCount, computeMeasurements: false);
                        _shownSliceFull = overviewFull;
                        _shownSliceStart = _fullViewStart;
                        _shownSlicePointCount = _fullViewPointCount;
                    }

                    displayedSnapshot = _shownSlice;
                }

                if (displayedSnapshot is not null && !ReferenceEquals(_shownPlotSnapshot, displayedSnapshot))
                {
                    WaveformPlotControl.ShowSnapshot(displayedSnapshot);
                    _shownPlotSnapshot = displayedSnapshot;
                }
            }
            else
            {
                _shownPlotSnapshot = null;
                if (state == ConnectionState.Connecting)
                {
                    WaveformPlotControl.ShowEmpty("Connecting…", "Opening the oscilloscope connection.");
                }
                else if (connected)
                {
                    WaveformPlotControl.ShowEmpty("Waiting for waveform data", "Press Refresh, or wait for the live poll to finish.");
                }
                else
                {
                    WaveformPlotControl.ShowEmpty("No oscilloscope connected", "Connect USB hardware or choose Simulator in the connection panel, then press Connect.");
                }
            }

            UpdateTriggerPill(connected, settings);
            ApproxBadge.Visibility = displayedSnapshot?.Approximate == true ? Visibility.Visible : Visibility.Collapsed;
            CompositeBadge.Visibility = displayedSnapshot?.Composite == true && displayedSnapshot.Approximate != true ? Visibility.Visible : Visibility.Collapsed;

            // Surface deep-memory settings on the main waveform screen: only 20K and 40K
            // (wire values 2 and 4) get a badge; the default 4K stays uncluttered.
            DepthBadge.Visibility = deepMemory ? Visibility.Visible : Visibility.Collapsed;
            if (deepMemory)
            {
                DepthBadgeText.Text = $"MEMORY · {ScopeFormat.DepthName(settings!.StoreDepthValue)}";
            }

            FullBufferButton.Visibility = deepMemory ? Visibility.Visible : Visibility.Collapsed;
            FullBufferButton.IsEnabled = editable && !_fullCaptureInFlight;

            CaptureMetaText.Text = snapshot is null
                ? "No capture"
                : $"{snapshot.CaptureId} · {snapshot.Timestamp:HH:mm:ss} · {string.Join(" / ", snapshot.Traces.Select(t => t.Label))}";

            UpdateMetrics(snapshot);

            // Screenshot panel.
            if (screenshot is not null)
            {
                if (!ReferenceEquals(_shownScreenshot, screenshot))
                {
                    ScreenImage.Source = CreateBitmap(screenshot);
                    _shownScreenshot = screenshot;
                }

                ScreenPlaceholder.Visibility = Visibility.Collapsed;
                ScreenshotMetaText.Text = $"{screenshot.CapturedAt:HH:mm:ss} · 800×480{(connected && connection?.IsSimulated == true ? " · simulated" : string.Empty)}";
            }
            else
            {
                ScreenImage.Source = null;
                _shownScreenshot = null;
                ScreenPlaceholder.Visibility = Visibility.Visible;
                ScreenshotMetaText.Text = "No capture yet";
            }

            // Control panel values and summaries.
            if (connected && settings is not null)
            {
                ApplySettingsToControls(settings, snapshot);
            }
            else
            {
                ResetReadoutControls();
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void UpdateTriggerPill(bool connected, ScopeSettings? settings)
    {
        string text = connected && settings is not null ? settings.TriggerStateText.ToUpperInvariant() : "OFFLINE";
        WaveformTriggerStateText.Text = text;
        Color background;
        Color foreground;
        if (!connected || settings is null)
        {
            background = Color.FromArgb(255, 20, 31, 51);
            foreground = Color.FromArgb(255, 148, 163, 184);
        }
        else if (settings.IsStopped)
        {
            background = Color.FromArgb(255, 58, 23, 27);
            foreground = Color.FromArgb(255, 252, 165, 165);
        }
        else if (text.Contains("TRIG", StringComparison.Ordinal))
        {
            background = Color.FromArgb(255, 15, 51, 41);
            foreground = Color.FromArgb(255, 110, 231, 183);
        }
        else
        {
            background = Color.FromArgb(255, 51, 40, 16);
            foreground = Color.FromArgb(255, 253, 211, 77);
        }

        TriggerPill.Background = new SolidColorBrush(background);
        WaveformTriggerStateText.Foreground = new SolidColorBrush(foreground);
    }

    private void UpdateMetrics(WaveformSnapshot? snapshot)
    {
        if (snapshot is not null && !_metricChannelExplicit)
        {
            bool has1 = snapshot.Traces.Any(t => t.Channel == 1);
            bool has2 = snapshot.Traces.Any(t => t.Channel == 2);
            _metricChannel = has1 || !has2 ? 1 : 2;
        }

        MetricCh1Button.IsChecked = _metricChannel == 1;
        MetricCh2Button.IsChecked = _metricChannel == 2;

        WaveformTrace? trace = snapshot?.Traces.FirstOrDefault(t => t.Channel == _metricChannel);
        SignalMeasurements? m = trace?.Measurements;
        if (m is null)
        {
            MetricVpp.Text = "—";
            MetricFreq.Text = "—";
            MetricRms.Text = "—";
            MetricMean.Text = "—";
            MetricDuty.Text = "—";
            MetricRise.Text = "—";
            return;
        }

        MetricVpp.Text = ScopeFormat.Fixed(m.Vpp, "V", 4);
        MetricFreq.Text = m.FrequencyHz is double frequency ? ScopeFormat.Fixed(frequency, "Hz", 4) : "—";
        MetricRms.Text = ScopeFormat.Fixed(m.Rms, "V", 4);
        MetricMean.Text = ScopeFormat.Fixed(m.Mean, "V", 4);
        MetricDuty.Text = m.DutyCyclePercent is double duty ? duty.ToString("0.0", CultureInfo.InvariantCulture) + " %" : "—";
        MetricRise.Text = m.RiseTimeSeconds is double rise ? ScopeFormat.Fixed(rise, "s", 3) : "—";
    }

    private void ResetReadoutControls()
    {
        TriggerStateBadgeText.Text = "—";
        TriggerFreqText.Text = "—";
        TriggerStateBadgeText.Foreground = _textMutedBrush;
        TriggerInfoText.Text = "Connect a scope to edit trigger settings.";
        AcquireInfoText.Text = "Connect a scope to edit acquisition settings.";
        MenuStateText.Text = "No scope connected.";
        ControlHeaderSummary.Text = "Connect a scope to edit settings";
    }

    private void ApplySettingsToControls(ScopeSettings settings, WaveformSnapshot? snapshot)
    {
        // Channel 1 / 2
        Ch1EnabledToggle.IsOn = settings.ChannelEnabled(1);
        Ch1ProbeCombo.SelectedIndex = settings.ProbeIndex(1);
        EnsureScaleOptions(1, settings.ProbeFactor(1));
        Ch1ScaleCombo.SelectedIndex = Math.Clamp(settings.VoltsPerDivIndex(1), 0, ScopeTables.VoltsPerDiv.Length - 1);
        Ch1CouplingCombo.SelectedIndex = Math.Clamp(settings.CouplingIndex(1), 0, ScopeTables.Coupling.Length - 1);
        Ch1BwCheck.IsChecked = settings.BandwidthLimit20MHz(1);
        Ch1OffsetText.Text = FormatOffset(settings.OffsetVolts(1));
        Ch1SummaryText.Text = ChannelSummary(settings, 1);

        Ch2EnabledToggle.IsOn = settings.ChannelEnabled(2);
        Ch2ProbeCombo.SelectedIndex = settings.ProbeIndex(2);
        EnsureScaleOptions(2, settings.ProbeFactor(2));
        Ch2ScaleCombo.SelectedIndex = Math.Clamp(settings.VoltsPerDivIndex(2), 0, ScopeTables.VoltsPerDiv.Length - 1);
        Ch2CouplingCombo.SelectedIndex = Math.Clamp(settings.CouplingIndex(2), 0, ScopeTables.Coupling.Length - 1);
        Ch2BwCheck.IsChecked = settings.BandwidthLimit20MHz(2);
        Ch2OffsetText.Text = FormatOffset(settings.OffsetVolts(2));
        Ch2SummaryText.Text = ChannelSummary(settings, 2);

        // Trigger
        TriggerStateBadgeText.Text = settings.TriggerStateText;
        TriggerStateBadgeText.Foreground = settings.IsStopped ? _dangerBrush : settings.TriggerStateText.Contains("Trig", StringComparison.Ordinal) ? _successBrush : _warningBrush;
        TriggerFreqText.Text = settings.TriggerFrequencyHz > 0 ? ScopeFormat.Si(settings.TriggerFrequencyHz, "Hz") : "—";
        TriggerModeCombo.SelectedIndex = Math.Clamp(settings.TriggerModeIndex, 0, ScopeTables.TriggerModes.Length - 1);
        TriggerSourceCombo.SelectedIndex = Math.Clamp(settings.TriggerSourceIndex, 0, ScopeTables.TriggerSources.Length - 1);
        TriggerTypeCombo.SelectedIndex = Math.Clamp(settings.TriggerTypeIndex, 0, ScopeTables.TriggerTypes.Length - 1);
        TriggerSlopeCombo.SelectedIndex = Math.Clamp(settings.EdgeSlopeIndex, 0, ScopeTables.EdgeSlopes.Length - 1);
        TriggerCouplingCombo.SelectedIndex = Math.Clamp(settings.TriggerCouplingIndex, 0, ScopeTables.TriggerCouplings.Length - 1);
        if (settings.TriggerLevelVolts is double level)
        {
            TriggerLevelBox.Value = Math.Round(level, 3);
            TriggerLevelBox.IsEnabled = true;
            TriggerLevelApplyButton.IsEnabled = true;
            string slope = ScopeTables.EdgeSlopes[Math.Clamp(settings.EdgeSlopeIndex, 0, 1)];
            TriggerInfoText.Text = $"Level {ScopeFormat.Fixed(level, "V", 4)} on CH{settings.TriggerChannel} · {slope} edge · holdoff {ScopeFormat.Si(settings.TriggerHoldoffSeconds, "s")}";
        }
        else
        {
            TriggerLevelBox.Value = double.NaN;
            TriggerLevelBox.IsEnabled = false;
            TriggerLevelApplyButton.IsEnabled = false;
            string source = ScopeTables.TriggerSources[Math.Clamp(settings.TriggerSourceIndex, 0, ScopeTables.TriggerSources.Length - 1)];
            TriggerInfoText.Text = $"Source {source} has fixed scaling. Select CH1 or CH2 to set a voltage trigger level.";
        }

        TriggerInfoText.Text += " Trigger mode changes open the scope's Trigger menu and press FN-4.";

        // Acquire
        TimebaseCombo.SelectedIndex = Math.Clamp(settings.TimebaseIndex, 0, ScopeTables.TimebaseSecondsPerDiv.Length - 1);
        AcquireModeCombo.SelectedIndex = Math.Clamp(settings.AcquireModeIndex, 0, ScopeTables.AcquireModes.Length - 1);
        AveragesCombo.SelectedIndex = Math.Clamp(settings.AveragesIndex, 0, ScopeTables.Averages.Length - 1);
        AveragesCombo.IsEnabled = settings.AcquireModeIndex == 2;
        int depthIndex = Array.IndexOf(ScopeTables.StoreDepthValues, settings.StoreDepthValue);
        DepthCombo.SelectedIndex = depthIndex;
        MenuVisibleToggle.IsOn = settings.SideMenuVisible;

        double pointsPerDiv = settings.PointsPerDiv();
        int recordPoints = (int)Math.Round(pointsPerDiv * settings.ScreenDivisions);
        string averageText = settings.AcquireModeIndex == 2 ? $" · {settings.AveragesCount ?? 0}× average" : string.Empty;
        AcquireInfoText.Text = $"Display window ≈ {recordPoints:N0} points · {ScopeFormat.Si(settings.SecondsPerDiv() / pointsPerDiv, "s")}/sample · {ScopeFormat.DepthName(settings.StoreDepthValue)} depth{averageText} · menu ID {settings.MenuId}";

        // Keys tab context
        int keyIndex = KeysCombo.SelectedIndex;
        if (keyIndex >= 0 && keyIndex < ScopeKeys.All.Count)
        {
            ScopeKey key = ScopeKeys.All[keyIndex];
            KeyDescriptionText.Text = $"{key.Name} (code {key.Code}): {key.Description}";
        }

        MenuStateText.Text = $"Open menu ID: {settings.MenuId} · side menu {(settings.SideMenuVisible ? "shown" : "hidden")} · multi-purpose knob and soft keys act on the open menu.";
    }

    private void EnsureScaleOptions(int channel, int probeFactor)
    {
        ref int cachedProbe = ref _ch1ScaleProbe;
        ComboBox combo = Ch1ScaleCombo;
        if (channel == 2)
        {
            cachedProbe = ref _ch2ScaleProbe;
            combo = Ch2ScaleCombo;
        }

        if (cachedProbe == probeFactor && combo.Items.Count == ScopeTables.VoltsPerDiv.Length)
        {
            return;
        }

        string[] items = ScopeTables.VoltsPerDiv
            .Select(v => ScopeFormat.EffectiveVoltsPerDiv(v * probeFactor))
            .ToArray();
        combo.ItemsSource = items;
        cachedProbe = probeFactor;
    }

    private static string ChannelSummary(ScopeSettings settings, int channel)
    {
        string state = settings.ChannelEnabled(channel) ? string.Empty : " · OFF";
        string coupling = ScopeTables.Coupling[Math.Clamp(settings.CouplingIndex(channel), 0, ScopeTables.Coupling.Length - 1)];
        return $"{ScopeFormat.EffectiveVoltsPerDiv(settings.VoltsPerDiv(channel))} · {coupling} · {settings.ProbeFactor(channel)}× probe{state}";
    }

    private static string FormatOffset(double volts)
    {
        if (Math.Abs(volts) < 0.0005)
        {
            return "0 V";
        }

        return volts.ToString("+0.00;-0.00;0", CultureInfo.InvariantCulture) + " V";
    }

    private static WriteableBitmap CreateBitmap(Screenshot screenshot)
    {
        WriteableBitmap bitmap = new(Screenshot.Width, Screenshot.Height);
        byte[] pixels = new byte[Screenshot.Width * Screenshot.Height * 4];
        byte[] rgb = screenshot.Rgb;
        int source = 0;
        int destination = 0;
        for (int i = 0; i < Screenshot.Width * Screenshot.Height; i++)
        {
            pixels[destination] = rgb[source + 2];     // B
            pixels[destination + 1] = rgb[source + 1]; // G
            pixels[destination + 2] = rgb[source];     // R
            pixels[destination + 3] = 255;             // A
            source += 3;
            destination += 4;
        }

        using Stream stream = bitmap.PixelBuffer.AsStream();
        stream.Write(pixels, 0, pixels.Length);
        bitmap.Invalidate();
        return bitmap;
    }
}
