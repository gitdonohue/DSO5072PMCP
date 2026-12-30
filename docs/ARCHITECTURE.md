# Architecture

## Overview

```mermaid
flowchart LR
    subgraph WinUI["HantekDso.App (WinUI 3, unpackaged x64)"]
        UI["MainWindow\nWaveformPlot · control panel · activity"]
        HOST["AppHost"]
        MCPHTTP["McpHttpServer\nStreamable HTTP /mcp"]
        SINK["McpActivitySink"]
    end

    CLI["HantekDso.Cli\nstdio MCP host"]
    TOOLS["HantekDso.Mcp\nScopeMcpTools (13 tools)"]
    SVC["ScopeService\nsingle async gate · snapshots · activity"]
    CLIENT["DsoClient\nframing · pacing · retries · safe writes"]
    SIM["SimulatorTransport\nSimulatedScope"]
    DST["DstUsbTransport\ndstusb.sys IOCTLs"]
    WIN["WinUsbTransport\nWinUSB P/Invoke"]
    SCOPE[("DSO5072P / DSO5000P\nrear USB-B: 049F:505A")]

    UI --> HOST
    HOST --> SVC
    HOST --> MCPHTTP
    MCPHTTP --> TOOLS
    CLI --> TOOLS
    TOOLS --> SVC
    TOOLS --> SINK
    SINK -. activity .-> HOST
    SVC --> CLIENT
    CLIENT --> SIM
    CLIENT --> DST
    CLIENT --> WIN
    DST --> SCOPE
    WIN --> SCOPE
```

- `HantekDso.Core` has no WinUI or MCP dependency and targets `net10.0`; it can be reused from a console, service or test harness.
- `HantekDso.Mcp` depends only on Core and `ModelContextProtocol.Core`; the same `ScopeMcpTools` class is hosted by ASP.NET Core inside the WinUI process and by the stdio CLI.
- The WinUI app owns exactly one `AppHost`, which owns one `ScopeService` and one in-process `McpHttpServer`. Both the UI and MCP tools call the same service.

## Threading and state

`ScopeService` serializes every device interaction with a `SemaphoreSlim(1,1)` and executes synchronous protocol work inside `Task.Run`. This matters because:

- The scope requires at least **80 ms between requests** and **~300 ms of quiet after a settings write**; interleaving UI polls with MCP calls would otherwise merge/reject frames.
- `DsoClient` is deliberately synchronous and not thread-safe.
- `PollAsync` uses `WaitAsync(0)` and is skipped when another operation is running, so background UI polling can never queue a backlog.

After each mutation the service updates immutable snapshots (`CurrentSettings`, `LastCapture`, `LastScreenshot`, `Connection`, `LastError`) and raises `StateChanged`. `AppHost` marshals both `StateChanged` and activity entries onto the WinUI dispatcher (`DispatcherQueue.TryEnqueue`). `MainWindow.SyncUiFromState()` reads the snapshots only — it performs no I/O.

Screenshot and capture timestamps use `Volatile` reads/writes; configuration controls are repopulated while an `_updatingUi` guard suppresses recursive change events.

## Protocol implementation

### Framing (`Protocol/DsoProtocol.cs`)

```
'S'|'C'  len_lo  len_hi  cmd  payload…  sum
```

- `len` = cmd + payload + checksum; frame length = `len + 3`.
- `sum` = 8-bit sum of bytes `0..len+1`; `0x66` is accepted as a wildcard on replies.
- Replies set bit 7 of the command (`cmd | 0x80`).
- `DsoDeframer` resynchronises after garbage or a bad checksum, caps impossible lengths (> `0x3000`) to avoid a stray marker stalling the stream, and supports byte-by-byte feeding.

### Client (`Client/DsoClient.cs`)

- Enforces request pacing, drains stale data, then pings with echo `0xA5, attempt` up to 10 times because the scope often drops the first frame after claiming the interface.
- Retries timed-out idempotent requests and chunked transfers (first-packet timeout 2 s, stream timeout 30 s for files/screenshots).
- **Settings write guard:** `SetFields` refuses fields outside the verified-safe whitelist:
  - `VERT-CH{1,2}-{DISP,VB,COUP,20MHZ,PROBE,POS}`
  - `TRIG-{TYPE,SRC,COUP,VPOS,EDGE-SLOPE,HOLDTIME,VIDEO-*,PULSE-*,SLOPE-*,OVERTIME-*}`
  - `WriteSettings` refuses blocks whose depth byte is not one of `0,2,4,6,7`.
- **Key-driven settings:** `SetTimebase` steps with `HZ-TBADD/TBSUB`; `SetTriggerMode` opens the Trigger menu, ensures the side menu is visible, presses `FN-4`, restores menu visibility; `SetAcquireMode`, `SetAverages`, `SetMemoryDepth` open the Acquire menu (again ensuring visibility) and press the relevant soft keys. `OpenMenu` returns early when `CONTROL-MENUID` already names the target menu, because pressing the key again while the menu is hidden can retoggle it on hardware. Each press is followed by settings read-back polling until the field changes or a retry/timeout expires. On 100 ms-read-back transports (all real USB transports) the requested 300 ms post-press settle for `FN-4` is honoured in full; the simulator's 0 ms delay keeps tests fast. Physical DSO5072P testing showed that a shortened settle caused a second `FN-4` press to double-toggle before the first change appeared.
- **Waveform stream:** sends `0x02 01 <source>` and consumes `0x82` frames until `SUB_END`: `SUB_START` announces a 24-bit sample count, `SUB_DATA` chunks carry signed 8-bit counts (≤10,000/frame), `SUB_ERROR` marks a channel with no data. With source `4`, channels are identified by start-frame order (CH1, CH2, math). The client always drains through `SUB_END` before raising `DsoNoDataException`, preventing a stale END frame from corrupting the next request.
- **Chunked transfers:** file reads (`0x10`) verify the final 8-bit checksum; screenshot reads (`0x20`) intentionally do not because the scope checksums the live framebuffer after transmission. Screenshots must be exactly 768,000 bytes (800×480 RGB565 LE).
- **No debug protocol:** marker `'C'` factory commands are not used.

### Settings (`Settings/`)

- `protocol.inf` and `keyprotocol.inf` are embedded resources parsed into `SettingsLayout` (208-byte block; 2- and 8-byte fields signed little-endian, 1-byte unsigned).
- Tables mirror the scope's menu indexes: 13 V/div steps (1 mV–10 V before probe factor), 32 timebase steps (2 ns–40 s/div), coupling/probe/trigger/acquisition enums, 49 keys with human descriptions.
- `ScopeSettings` is an immutable snapshot (`Raw`, `Values`) with unit conversions:
  - `volts = (sample − POS) / 25 × (VB × probe)`; `POS` is in screen counts (25/div).
  - `time(i) = ((i − N/2) / (N / screenDivs)) × s/div + HORIZ-TRIGTIME`; `screenDivs` = 16 with side menu shown, 19.2 hidden.
  - `TRIG-VPOS` converts through the trigger source channel's scale and offset; trigger frequency is millihertz on the wire.
  - Trigger state table: Stop, Ready, Auto, Trig'd, Scan, Stop, Armed. Both `0` and `5` are treated as stopped (`IsStopped`); a physical DSO5072P was observed reporting `5` after a single-shot capture.

### Capture pipeline (`ScopeService`)

1. Read settings, then read the raw waveform(s) with the current settings snapshot. For `source=4` with both CH1 and CH2 enabled, hardware that is free-running/untriggered may return only one channel per reply. `ReadWaveformBatch` retries up to 4 times within the timeout, returns immediately if a reply contains every enabled channel, and otherwise combines channels seen across consecutive replies (returning early once all are collected). `Composite` is set when traces came from more than one reply; `FillMissingEnabledChannels` can additionally reuse the most recent trace (≤15 s old, recalibrated with current settings) for a channel still missing, so the UI stays dual-channel. The scope is not required to return successful results in a fixed pattern; this path is covered by the simulator's `SingleChannelPerAllReads` test hook.
2. Calibrate samples to volts/time, compute full-record measurements (`SignalMeasurementEngine`), assign a `cap-NNNN` ID, and store the immutable `WaveformSnapshot` (origin, approximate, composite, settings, traces).
3. If `ReadWaveform` raises `DsoNoDataException` and fallback is allowed: read the screenshot, then `ScreenTraceExtractor` finds yellow/cyan trace pixels in the plot area, removes full-width overlay rows, takes per-column medians, interpolates gaps, suppresses the trigger-marker edge columns, and resamples at 200 points/division in screen divisions. The resulting snapshot has `Origin="screen-fallback"` and `Approximate=true`.
4. The snapshot's `RawSamples`, `TimeSeconds`, `Volts`, per-trace `Measurements` and `ScopeSettings` are used by the WinUI plot, CSV export and MCP tools. MCP downsamples arrays to `maxPoints` after measurements are computed.

### Measurements (`Analysis/SignalMeasurementEngine.cs`)

Port of the reference host-side analysis: 10% hysteresis mid-level crossing detection; period from first-to-last rising crossing divided by interval count; +width and duty from the first complete cycle; 10–90% rise time of the first rising edge; Vmax/Vmin/Vpp/mean/RMS always reported. A DC signal reports voltage statistics but no timing. Fewer than four samples returns `null`.

### Screenshot and PNG (`Models/Screenshot.cs`)

RGB565 is expanded bit-replicated to RGB888. PNG output uses a minimal hand-written encoder (signature, IHDR, zlib-compressed scanlines with filter 0, IEND, CRC32) via `System.IO.Compression.ZLibStream`, so Core needs no System.Drawing/ImageSharp/Win2D dependency.

## Transports

### Simulator (`Simulator/`)

`SimulatedScope` handles framed requests under a lock, generates replies as real frame bytes, and is wrapped by `SimulatorTransport` (`IScopeTransport`). It implements echo, settings read/write (copying only safe fields), waveform streams for CH1/CH2/MATH/all, screenshots, files (`/protocol.inf`, `/keyprotocol.inf`, `/sim.txt`), lock/remote, measure text and front-panel keys including soft-menu cycles. Like real hardware, soft keys `FN-1…FN-6` are ignored while `CONTROL-DISP-MENU` is hidden, so simulator tests cover the menu-visibility handling required by the physical scope. The generated 800×480 screen renders a graticule, both traces, ground/trigger markers, labels, a side menu and status bar with a tiny built-in 5×7 bitmap font. This lets tests and the app exercise the **real** `DsoClient` parser and pacing code with zero hardware.

`SimulatedScope.RefuseWaveformReads` is a test hook used to verify the screenshot fallback.

### Hantek vendor driver (`DstUsbTransport`)

- Opens `\\.\Ezusb-{0..3}` with `FILE_FLAG_OVERLAPPED`.
- `Write` uses IOCTL `0x22200D`; `Read` uses IOCTL `0x222012`.
- Input buffer = 4-byte pipe index (default 0 = bulk OUT, 1 = bulk IN; overridable with `HANTEK_DSO_PIPE_OUT` / `HANTEK_DSO_PIPE_IN`); payload is passed in the "output buffer" pointer, matching the driver's MDL-based bulk handler.
- Timeouts cancel the pending IRP with `CancelIoEx` and complete `GetOverlappedResult` before freeing pinned buffers.

### WinUSB (`WinUsbTransport`)

- `FindDevicePaths()` enumerates `GUID_DEVINTERFACE_USB_DEVICE` with SetupAPI, filters interface paths containing `vid_049f&pid_505a`, and returns them sorted by enumeration order.
- `Open()` calls `WinUsb_Initialize`, queries interface 0 and its bulk pipes, preferring endpoints `0x02` (OUT) and `0x81` (IN), and fails with driver guidance if the device is not WinUSB-bound.
- Reads/writes use pinned buffers + `NativeOverlapped` + wait events; timeouts cancel, collect the overlapped result and reset the pipe. Both transports run cleanly on non-Windows builds because discovery and opening are guarded by `OperatingSystem.IsWindows()`.

`ScopeDeviceCatalog` merges detected vendor/WinUSB devices with the always-present simulator and maps ids (`auto`, `simulator`, `dstusb:N`, `winusb:<path>`) to transports.

## MCP integration

### In-app HTTP (`Services/McpHttpServer.cs`)

- ASP.NET Core minimal Kestrel host with `ListenLocalhost(port)`, no server header, logging cleared, `AllowedHosts` limited to loopback. Default port `5057`; optional fallback to the next 10 ports when the preferred port is busy (unless the port was explicitly configured).
- `AddMcpServer(...).WithHttpTransport(HttpServerSessionMode.Stateless).WithTools<ScopeMcpTools>()`, `MapMcp("/mcp")`, plus a small `GET /` status JSON.
- Registered singletons: `ScopeService`, `McpActivitySink`.
- On failure, `LastError` is surfaced in the app's MCP card and activity log; the app continues to run with a disabled endpoint.

### Stdio CLI (`HantekDso.Cli`)

- `mcp [--device auto|simulator|<id>]` builds a generic host, clears logging providers (stdout must stay pure JSON-RPC), optionally connects the given device, registers the same singletons and tools, and calls `.WithStdioServerTransport()`.
- If an initial device connection fails, the server still starts and prints the problem to stderr; an agent can call `connect_scope` to retry or switch to the simulator.
- `probe --device simulator` connects, captures CH1/CH2, reads a screenshot, writes a PNG to the temp folder and prints a JSON summary. `devices` lists detected transports + simulator.

### Tools and error mapping

`ScopeMcpTools` wraps every tool in `RunAsync`: successes report timing through `McpActivitySink`; expected exceptions (`DsoException`, `ArgumentException`, `KeyNotFoundException`, `IOException`, `UnauthorizedAccessException`, cancellation) become `McpException` with a concise message, which the SDK returns as a tool error. `get_screenshot` is the only tool returning `CallToolResult` directly (PNG `ImageContentBlock` + JSON `TextContentBlock`).

## WinUI app structure

- `App.xaml` — dark palette, surface/typography/button styles, `XamlControlsResources`.
- `MainWindow.xaml` — custom title bar with connection and MCP status pills, three-column body (sidebar / waveform+metrics+screen+activity / tabbed control panel), bottom `InfoBar` overlay for errors.
- `Controls/WaveformPlot` — pure WinUI `Canvas` drawing: graticule, trigger-time cursor, ground arrows, trigger-level dashed line + arrow, glow + crisp polylines per channel, legend, time labels, point/interval badge, empty states. Each `Polyline` owns its own `PointCollection`.
- `MainWindow.xaml.cs` — window sizing scaled by `XamlRoot.RasterizationScale`, device discovery/selection, connection lifecycle, 1 s live poll, UI action wrapper (`_actionBusy`, `BusyRing`, error `InfoBar`), control event handlers, state synchronisation, `WriteableBitmap` screenshot conversion, clipboard config copy, graceful close (`AppWindow.Closing` cancels once, disposes host, then closes). Clipboard copy retries transient `COMException`/OpenClipboard failures (e.g. clipboard history, password managers or other apps holding the clipboard), treats a failed `Clipboard.Flush()` as non-fatal and shows an InfoBar instead of allowing an exception to escape a click handler.
- `Services/AppHost.cs` — startup order (MCP server first, then simulator auto-connect or real-USB auto-connect only when a real device is present), activity collection, event marshalling.
- `Services/McpHttpServer.cs`, `Services/McpActivitySink` (in Mcp library), `Services/ActivityItem.cs`, `Services/AppLog.cs` (`%LOCALAPPDATA%\HantekDso50xx\app.log`).

The app requests 1460×960 DIPs multiplied by the rasterization scale, clamped to the display work area and centred. On display layouts narrower/shorter than the design, the body scrolls; content width is pinned to the scroll viewport with a 1,180 DIP minimum so the centre star column cannot expand past the right panel.

## Testing

`tests/HantekDso.Core.Tests` (55 tests):

- **Protocol:** framing layout/checksum, debug marker, byte-by-byte deframing, garbage/bad-checksum resync, wildcard checksum, multi-frame chunks, oversized payload.
- **Settings:** layout/key loading, defaults, trigger state mapping (including `0` and `5` both meaning Stop), signed 16/64-bit encode, timebase/scale tables, 16 vs 19.2 division time axes, voltage/count conversions and position maths, SI/fixed formatting.
- **Measurements:** sine, square, DC and short buffers.
- **Client/simulator:** echo, calibrated raw waveforms, channel-off no-data (including subsequent request after an error stream), whitelist enforcement, depth guard, every key-driven setter, repeated key-driven trigger/acquire changes while the side menu is hidden, menu restoration, screenshot/file/measure/lock commands, front-panel keys, lost-first-frame retry, catalog discovery.
- **Service:** connect/capture/disconnect, channel/probe/offset semantics, trigger/acquisition validation, menu visibility and width change, single/run/stop/poll control flow, partial "all channels" replies merged across consecutive reads (`Composite=true`), screenshot fallback extraction accuracy, screenshot PNG + CSV export, serialized concurrency, activity log.
- **MCP tools:** device listing, connect/status, capture with downsampling and no-sample mode, screenshot image+metadata, channel/trigger/timebase/acquisition setters, control/key presses, disconnect error mapping, activity sink success/failure reports.

Manual end-to-end checks performed during development:

- WinUI launch in simulator, disconnected, and real-hardware modes; UI Connect/Single/Run/tab interactions; trigger-mode change via the combo; MCP HTTP calls changing settings with live UI update; clean WM_CLOSE shutdown; stdio MCP `initialize`/`tools/list`/`tools/call` including image content; and a published Release build smoke test.
- **Physical DSO5072P over WinUSB (Windows 11 build 26300):** settings decode matched the front panel (CH1 100 mV/div, CH2 200 mV/div, 2 ms/div, hidden menu, 19.2 divisions); 3,840-point waveform reads on both channels; 800×480 screenshots; CH1 offset and trigger-level 0x11 writes with read-back and restore; timebase 18→17→18 via keys; trigger mode Auto↔Normal via Trigger menu + FN-4; acquire mode Normal→Average 16×→Normal via Acquire menu; `scope_control(single)` stopped the scope with `TRIG-STATE=5`, `capture_waveform` returned `approximate=true` from screenshot extraction, and `run` resumed live acquisition. The WinUI Single/Run buttons were exercised through UI Automation on the physical scope. Two hardware-only issues found during this pass were fixed and covered by tests: `TRIG-STATE=5` as Stop and the 300 ms key settle/menu visibility behavior.
- On that machine Hantek's `dstusb` driver failed to load under VBS/HVCI, so WinUSB was used; the vendor-driver transport remains code-reviewed against the driver binary but not runtime-tested.
- Clipboard resilience was verified by invoking the app's **Copy URL** button while another process held the Windows clipboard open: the app stayed running, retried, logged the `0x800401D0` OpenClipboard failures, and a subsequent copy after the lock was released succeeded. A transient `Clipboard.Flush()` failure during an earlier copy had previously crashed the app and is now non-fatal.
- Free-running partial-channel behavior was observed on the physical DSO5072P (Auto trigger, 0 Hz counter, 8 ms/div, both channels 1 V/div): repeated `source=4` reads returned CH1-only, CH2-only, and occasionally both. After the merge fix, five repeated MCP captures each returned both CH1 and CH2 (three flagged `composite: true` after combining reads, two direct single-read pairs), and the WinUI plot stayed dual-channel. MCP `get_screenshot` was re-tested through the MCP gateway after switching to base64 encoding via `ImageContentBlock.FromBytes`.
