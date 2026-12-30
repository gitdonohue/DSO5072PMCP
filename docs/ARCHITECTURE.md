# Architecture

## Overview

```mermaid
flowchart LR
    subgraph WinUI["HantekDso.App (WinUI 3, unpackaged x64)"]
        UI["MainWindow\nWaveformPlot · BufferOverview · control panel · activity"]
        HOST["AppHost"]
        MCPHTTP["McpHttpServer\nStreamable HTTP /mcp"]
        SINK["McpActivitySink"]
    end

    CLI["HantekDso.Cli\nstdio MCP host"]
    TOOLS["HantekDso.Mcp\nScopeMcpTools (16 tools)"]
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

After each mutation the service updates immutable snapshots (`CurrentSettings`, `LastCapture`, `LastFullBuffer`, `LastScreenshot`, `Connection`, `LastError`) and raises `StateChanged`. `AppHost` marshals both `StateChanged` and activity entries onto the WinUI dispatcher (`DispatcherQueue.TryEnqueue`). `MainWindow.SyncUiFromState()` reads the snapshots only — it performs no I/O.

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
- **Channel on/off guard:** `ScopeService.SetChannelAsync` temporarily hides the scope's side menu (`FN-0`) around any `0x11` write that changes `VERT-CHn-DISP`, then restores the previous menu visibility. Firmware 3.40 can freeze screen and USB on channel-enable writes while a menu is open (documented upstream for Save/Recall and Acquire; observed once on the DSO5072P while the CH1 side menu was open), requiring a power cycle.
- **Settings write guard:** `SetFields` refuses fields outside the verified-safe whitelist:
  - `VERT-CH{1,2}-{DISP,VB,COUP,20MHZ,PROBE,POS}`
  - `TRIG-{TYPE,SRC,COUP,VPOS,EDGE-SLOPE,HOLDTIME,VIDEO-*,PULSE-*,SLOPE-*,OVERTIME-*}`
  - `WriteSettings` refuses blocks whose depth byte is not one of `0,2,4,6,7`.
- **Key-driven settings:** `SetTimebase` steps with `HZ-TBADD/TBSUB`; `SetTriggerMode` opens the Trigger menu, ensures the side menu is visible, presses `FN-4`, restores menu visibility; `SetAcquireMode`, `SetAverages`, `SetMemoryDepth` open the Acquire menu (again ensuring visibility) and press the relevant soft keys. `OpenMenu` returns early when `CONTROL-MENUID` already names the target menu, because pressing the key again while the menu is hidden can retoggle it on hardware. Each press is followed by settings read-back polling until the field changes or a retry/timeout expires. On 100 ms-read-back transports (all real USB transports) the requested 300 ms post-press settle for `FN-4` is honoured in full; the simulator's 0 ms delay keeps tests fast. Physical DSO5072P testing showed that a shortened settle caused a second `FN-4` press to double-toggle before the first change appeared.
- **Waveform stream:** sends `0x02 01 <source>` and consumes `0x82` frames until `SUB_END`: `SUB_START` announces a 24-bit sample count, `SUB_DATA` chunks carry signed 8-bit counts (≤10,000/frame), `SUB_ERROR` marks a channel with no data. With source `4`, channels are identified by start-frame order (CH1, CH2, math). For source `4`, the client drains through `SUB_END` even after per-channel errors. A physical DSO5072P answers an empty **single-channel** request with only `0x82 03 <ch>` and **no** `SUB_END`, so `DsoClient.ReadWaveform` raises `DsoNoDataException` immediately for that case (after consuming the error frame); the simulator mirrors this frame layout.
- **Chunked transfers:** file reads (`0x10`) verify the final 8-bit checksum; screenshot reads (`0x20`) intentionally do not because the scope checksums the live framebuffer after transmission. Screenshots must be exactly 768,000 bytes (800×480 RGB565 LE).
- **Factory shell limited to full-buffer capture:** marker `'C'` command `0x11` is used **only** by `ScopeService.CaptureFullBufferAsync` on real hardware, and only for read-only operations: `pidof dso.exe`, small `dd if=/proc/<pid>/mem ... | base64` reads of four globals/pointers, `dd if=/proc/<pid>/mem of=/tmp/hantek_full_chN.bin bs=4096 skip=... count=...` to copy the channel buffer pages into a tmpfs file, and `rm -f` of those two exact temporary paths. No factory settings writes, calibration access, arbitrary shell input or `/proc/pid/mem` writes are issued. Shell replies are kept tiny because replies of ~8 KB triggered USB endpoint errors; the bulk buffer data is transferred with the normal `0x10` file reader (verified checksum). The record-count global is validated against the depth (4,000 / 20,000 / 40,000) before any buffer is read; a mismatch raises `DsoUnsupportedException` and leaves the scope running.

### Settings (`Settings/`)

- `protocol.inf` and `keyprotocol.inf` are embedded resources parsed into `SettingsLayout` (208-byte block; 2- and 8-byte fields signed little-endian, 1-byte unsigned).
- Tables mirror the scope's menu indexes: 13 V/div steps (1 mV–10 V before probe factor), 32 timebase steps (2 ns–40 s/div), coupling/probe/trigger/acquisition enums, 49 keys with human descriptions.
- `ScopeSettings` is an immutable snapshot (`Raw`, `Values`) with unit conversions:
  - `volts = (sample − POS) / 25 × (VB × probe)`; `POS` is in screen counts (25/div).
  - `time(i) = ((i − N/2) / (N / screenDivs)) × s/div + HORIZ-TRIGTIME`; `screenDivs` = 16 with side menu shown, 19.2 hidden.
  - `TRIG-VPOS` converts through the trigger source channel's scale and offset; trigger frequency is millihertz on the wire.
  - Trigger state table: Stop, Ready, Auto, Trig'd, Scan, Stop, Armed. Both `0` and `5` are treated as stopped (`IsStopped`); a physical DSO5072P was observed reporting `5` after a single-shot capture.

### Capture pipeline (`ScopeService`)

1. Read settings, then read the raw waveform(s) with the current settings snapshot. Hardware may return only one channel for an `all` request, or even **no data at all** for the combined request (observed at 40K depth with CH2 enabled and CH1 off). `ReadWaveformBatch` returns immediately if the combined reply contains every enabled channel; otherwise it requests each missing enabled channel explicitly (`source=0` for CH1, `source=1` for CH2), polling up to five passes with 150 ms waits within the timeout because a channel frame is only available once the scope queues it for display. `Composite` is set when traces came from more than one reply; `FillMissingEnabledChannels` can additionally reuse the most recent trace (≤15 s old, recalibrated with current settings) for a channel still missing, so the UI stays dual-channel. Simulator hooks `SingleChannelPerAllReads` and `FailCombinedReads` cover both cases.
2. Calibrate samples to volts/time, compute full-record measurements (`SignalMeasurementEngine`), assign a `cap-NNNN` ID, and store the immutable `WaveformSnapshot` (origin, approximate, composite, settings, traces).
3. If `ReadWaveform` raises `DsoNoDataException` and fallback is allowed: read the screenshot, then `ScreenTraceExtractor` finds yellow/cyan trace pixels in the plot area, removes full-width overlay rows, takes per-column medians, interpolates gaps, suppresses the trigger-marker edge columns, and resamples at 200 points/division in screen divisions. The resulting snapshot has `Origin="screen-fallback"` and `Approximate=true`.
4. The snapshot's `RawSamples`, `TimeSeconds`, `Volts`, per-trace `Measurements` and `ScopeSettings` are used by the WinUI plot, CSV export and MCP tools. MCP downsamples arrays to `maxPoints` after measurements are computed.

### Full-buffer capture (`ScopeService.CaptureFullBufferAsync`)

The USB waveform stream only returns the on-screen window (3,200 / 6,400 / 12,800 points at 4K / 20K / 40K). The scope's complete record is 4,000 / 20,000 / 40,000 points (50 divisions around the trigger), with the displayed window a slice of it.

1. **Simulator:** `SimulatedScope` generates the full `short[]` record centered on the trigger; `GenerateChannelSamples` returns the displayed-window slice `[windowStart, windowStart + windowPoints)`, so simulated USB windows and the full buffer are the same data. `CaptureSimulatedFullBuffer` runs the same Run/Stop/resume key flow and reads the frozen record.
2. **Hardware (DSO5072P, stock firmware 3.40.0 / 210225):**
   - The scope is stopped with the Run/Stop key if it was running (polled until `TRIG-STATE` is Stop), so the capture is a consistent frozen acquisition. If it was already stopped it is left stopped.
   - `pidof dso.exe` returns the scope application pid. The context pointer is read from `/dso.exe` global `0x0117DE1C`; the per-channel buffer pointer table is at `ctx + 0x38 + (channel − 1) * 8`. The record-count global `0x00A5C264` must equal the expected nominal record length for the current depth. Each buffer is signed 16-bit counts (25 per division, including vertical position) followed by 64 extra samples beyond the nominal depth.
   - Whole 4 KB pages covering `(recordPoints + 64) * 2` bytes are copied with `dd` into `/tmp/hantek_full_chN.bin`, downloaded over the normal `0x10` file command with checksum validation, sliced to the nominal record length, and the temporary file is removed.
   - Acquisition is resumed with Run/Stop (retried, read-back polled) when we stopped it. The scope characteristic `Auto` state can appear briefly before the next trigger; polling settles on `Trig'd`.
3. **Window mapping:** for the captured settings, `windowPoints = round(PointsPerDiv() × ScreenDivisions)` and `windowStart = round((recordPoints − windowPoints)/2 + HORIZ-TRIGTIME / dt)`, where `dt = SecondsPerDiv() / PointsPerDiv()`. This was validated against scope screenshots at 20K and 40K (window slice correlation 0.94–0.96) and by a +5 µs horizontal-position step shifting the window by 20 samples at 250 ns/pt.
4. **Model:** `FullBufferSnapshot` holds the captured settings, raw `short[]` traces, record points, window start/points, and helpers `SampleIntervalSeconds`, `RecordDurationSeconds`, `TimeAt(index)` (time 0 = trigger at `RecordPoints / 2`) and `SliceToSnapshot(start, count)` which builds a calibrated `WaveformSnapshot` for any slice (used by the main plot when panning and by MCP).

### Measurements (`Analysis/SignalMeasurementEngine.cs`)

Port of the reference host-side analysis: 10% hysteresis mid-level crossing detection; period from first-to-last rising crossing divided by interval count; +width and duty from the first complete cycle; 10–90% rise time of the first rising edge; Vmax/Vmin/Vpp/mean/RMS always reported. A DC signal reports voltage statistics but no timing. Fewer than four samples returns `null`.

### Screenshot and PNG (`Models/Screenshot.cs`, `Rendering/`)

RGB565 is expanded bit-replicated to RGB888. PNG output uses a minimal hand-written encoder (signature, IHDR, zlib-compressed scanlines with filter 0, IEND, CRC32) via `System.IO.Compression.ZLibStream`, so Core needs no System.Drawing/ImageSharp/Win2D dependency.

`Rendering/CaptureImageRenderer` renders cached snapshots as scope-style SVG or PNG. Shared preparation decimates each trace to at most 1,600 points (full records and window slices alike), calibrates Y as `volts / Vdiv + POS/25` on a shared ±4-division grid, and chooses 1-2-2.5-5-10 tick steps anchored at 0. SVG output is a standalone 1200-px document with title/subtitle/legend/badges, graticule, trigger line, glow+crisp trace paths, and for full buffers a shaded on-screen-window band plus a second on-screen-window panel. PNG output (1200×620 waveform, 1200×830 full buffer) uses a small in-memory RGB raster canvas (Bresenham lines with alpha blending, filled rects, dashed lines) and the existing 5×7 bitmap font (extended with `,`), then `RgbPngEncoder` (same PNG format as screenshots). No scope I/O is involved.

## Transports

### Simulator (`Simulator/`)

`SimulatedScope` handles framed requests under a lock, generates replies as real frame bytes, and is wrapped by `SimulatorTransport` (`IScopeTransport`). It implements echo, settings read/write (copying only safe fields), waveform streams for CH1/CH2/MATH/all, screenshots, files (`/protocol.inf`, `/keyprotocol.inf`, `/sim.txt`), lock/remote, measure text and front-panel keys including soft-menu cycles. Waveform windows are sliced from a synthetic full record (4,000 / 20,000 / 40,000 points) so the full-buffer overview and `capture_full_buffer` exercise the same contract as hardware. Like real hardware, soft keys `FN-1…FN-6` are ignored while `CONTROL-DISP-MENU` is hidden, so simulator tests cover the menu-visibility handling required by the physical scope. The generated 800×480 screen renders a graticule, both traces, ground/trigger markers, labels, a side menu and status bar with a tiny built-in 5×7 bitmap font. This lets tests and the app exercise the **real** `DsoClient` parser and pacing code with zero hardware.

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

`ScopeMcpTools` wraps every tool in `RunAsync`: successes report timing through `McpActivitySink`; expected exceptions (`DsoException`, `ArgumentException`, `KeyNotFoundException`, `IOException`, `UnauthorizedAccessException`, cancellation) become `McpException` with a concise message, which the SDK returns as a tool error. `get_screenshot` and `render_last_capture` (PNG) return `CallToolResult` directly: an `ImageContentBlock` plus a JSON `TextContentBlock` with metadata. `render_last_capture` in SVG mode returns a single JSON text block whose `svg` field holds the markup (HTML-unsafe escaping disabled so the XML stays readable). `get_last_capture` and `render_last_capture` are synchronous and perform no device I/O: they serialize/decimate the cached immutable `LastCapture` / `LastFullBuffer` snapshots and mark responses with `cached: true`; `capture_waveform` and `capture_full_buffer` share the same payload builders and omit `cached`.

## WinUI app structure

- `App.xaml` — dark palette, surface/typography/button styles, `XamlControlsResources`.
- `MainWindow.xaml` — custom title bar with connection and MCP status pills, three-column body (sidebar / waveform+metrics+screen+activity / tabbed control panel), bottom `InfoBar` overlay for errors.
- `Controls/WaveformPlot` — pure WinUI `Canvas` drawing: graticule, trigger-time cursor, ground arrows, trigger-level dashed line + arrow, glow + crisp polylines per channel, legend, time labels, point/interval badge (with `· 20K depth` / `· 40K depth` when deep memory is selected), empty states. Each `Polyline` owns its own `PointCollection`.
- `Controls/BufferOverview` — compact overview strip (shown under the main plot when a full-buffer capture matches the current 20K/40K depth): draws the complete record's CH1/CH2 traces (from raw `short[]` counts), a dashed trigger line at the record centre, a dashed amber outline for the scope's on-screen window, and a solid accent viewport box for the slice shown in the main plot. Clicking outside the box jumps it there; dragging pans (`ViewChanged` → `MainWindow` builds a slice snapshot); double-click resets to the scope window (`ResetRequested`). Header labels read `FULL BUFFER · 40,000 pts · 400 ms · 40K` and `VIEW · 12,800 pts · 128 ms · 3.1× zoom`.
- `MainWindow` header badges: trigger state pill, `APPROX · SCREEN` (screenshot fallback), `MERGED READS` (composite partial replies) and `MEMORY · 20K`/`MEMORY · 40K` (visible only when `ACQURIE-STORE-DEPTH` is above 4K), plus the **Full buffer** button. MCP `capture_waveform` reports `memoryDepth`/`memoryDepthValue`; `capture_full_buffer` and `scope_status.lastFullBuffer` expose full-buffer data.
- `MainWindow.xaml.cs` — window sizing scaled by `XamlRoot.RasterizationScale`, device discovery/selection, connection lifecycle, 1 s live poll, UI action wrapper (`_actionBusy`, `BusyRing`, error `InfoBar`), control event handlers, state synchronisation (including full-buffer slice browsing vs live window), full-buffer auto-capture on connect and depth change plus the manual button, `WriteableBitmap` screenshot conversion, clipboard config copy, graceful close (`AppWindow.Closing` cancels once, disposes host, then closes). Clipboard copy retries transient `COMException`/OpenClipboard failures (e.g. clipboard history, password managers or other apps holding the clipboard), treats a failed `Clipboard.Flush()` as non-fatal and shows an InfoBar instead of allowing an exception to escape a click handler.
- `Services/AppHost.cs` — startup order (MCP server first, then simulator auto-connect or real-USB auto-connect only when a real device is present), activity collection, event marshalling.
- `Services/McpHttpServer.cs`, `Services/McpActivitySink` (in Mcp library), `Services/ActivityItem.cs`, `Services/AppLog.cs` (`%LOCALAPPDATA%\HantekDso50xx\app.log`).

The app requests 1460×960 DIPs multiplied by the rasterization scale, clamped to the display work area and centred. On display layouts narrower/shorter than the design, the body scrolls; content width is pinned to the scroll viewport with a 1,180 DIP minimum so the centre star column cannot expand past the right panel.

The full-buffer overview is shown only when the current depth is above 4K and the captured `FullBufferSnapshot` matches that depth, is newer than the last depth change, and acquisition is connected. While the viewport box has been moved away from the scope window the main plot renders `SliceToSnapshot(...)` (labelled `FULL-BUFFER VIEW`) and ignores live-window updates; double-click resets to live. A full-buffer capture is triggered automatically once per depth on connect or when the depth changes (including MCP `set_acquisition`), and manually by the header button.

## Testing

`tests/HantekDso.Core.Tests` (62 tests):

- **Protocol:** framing layout/checksum, debug marker, byte-by-byte deframing, garbage/bad-checksum resync, wildcard checksum, multi-frame chunks, oversized payload.
- **Settings:** layout/key loading, defaults, trigger state mapping (including `0` and `5` both meaning Stop), signed 16/64-bit encode, timebase/scale tables, 16 vs 19.2 division time axes, voltage/count conversions and position maths, SI/fixed formatting.
- **Measurements:** sine, square, DC and short buffers.
- **Client/simulator:** echo, calibrated raw waveforms, channel-off no-data (including subsequent request after an error stream), whitelist enforcement, depth guard, every key-driven setter, repeated key-driven trigger/acquire changes while the side menu is hidden, menu restoration, screenshot/file/measure/lock commands, front-panel keys, lost-first-frame retry, catalog discovery.
- **Service:** connect/capture/disconnect, channel/probe/offset semantics, trigger/acquisition validation, menu visibility and width change, single/run/stop/poll control flow, 20K/40K memory depth record density (6,400/12,800 points at 16 divisions), full-buffer capture on the simulator (20,000/40,000-point records, window-slice placement, HORIZ-TRIGTIME shift, 40K single-channel, stop/resume rules, slice calibration), partial or empty "all channels" replies recovered through explicit single-channel reads (`Composite=true` when combined), screenshot fallback extraction accuracy, screenshot PNG + CSV export, serialized concurrency, activity log.
- **MCP tools:** device listing, connect/status, capture with downsampling and no-sample mode, full-buffer capture (record length, window range, 40K/20K fields, lastFullBuffer in status), cached last-capture reads (`get_last_capture` for waveform/full_buffer, `cached: true`, custom maxPoints, no new capture, no-samples mode, missing-cache errors), rendered captures (`render_last_capture` PNG image blocks with valid signature/IHDR dimensions and saved files, SVG markup validity/colors/titles, full-buffer dual-panel content, metadata-only error paths, no recapture), screenshot image+metadata, channel/trigger/timebase/acquisition setters, control/key presses, disconnect error mapping, activity sink success/failure reports.

Manual end-to-end checks performed during development:

- WinUI launch in simulator, disconnected, and real-hardware modes; UI Connect/Single/Run/tab interactions; trigger-mode change via the combo; MCP HTTP calls changing settings with live UI update; clean WM_CLOSE shutdown; stdio MCP `initialize`/`tools/list`/`tools/call` including image content; and a published Release build smoke test.
- **Physical DSO5072P over WinUSB (Windows 11 build 26300):** settings decode matched the front panel (CH1 100 mV/div, CH2 200 mV/div, 2 ms/div, hidden menu, 19.2 divisions); 3,840-point waveform reads on both channels; 800×480 screenshots; CH1 offset and trigger-level 0x11 writes with read-back and restore; timebase 18→17→18 via keys; trigger mode Auto↔Normal via Trigger menu + FN-4; acquire mode Normal→Average 16×→Normal via Acquire menu; `scope_control(single)` stopped the scope with `TRIG-STATE=5`, `capture_waveform` returned `approximate=true` from screenshot extraction, and `run` resumed live acquisition. The WinUI Single/Run buttons were exercised through UI Automation on the physical scope. Two hardware-only issues found during this pass were fixed and covered by tests: `TRIG-STATE=5` as Stop and the 300 ms key settle/menu visibility behavior.
- On that machine Hantek's `dstusb` driver failed to load under VBS/HVCI, so WinUSB was used; the vendor-driver transport remains code-reviewed against the driver binary but not runtime-tested.
- Clipboard resilience was verified by invoking the app's **Copy URL** button while another process held the Windows clipboard open: the app stayed running, retried, logged the `0x800401D0` OpenClipboard failures, and a subsequent copy after the lock was released succeeded. A transient `Clipboard.Flush()` failure during an earlier copy had previously crashed the app and is now non-fatal.
- Free-running partial-channel behavior was observed on the physical DSO5072P (Auto trigger, 0 Hz counter, 8 ms/div, both channels 1 V/div): repeated `source=4` reads returned CH1-only, CH2-only, and occasionally both. After the merge fix (now explicit single-channel reads for any missing channel), repeated MCP captures returned both CH1 and CH2 (flagged `composite: true` when combined from separate reads), and the WinUI plot stayed dual-channel. MCP `get_screenshot` was re-tested through the MCP gateway after switching to base64 encoding via `ImageContentBlock.FromBytes`.
- **Firmware hang and recovery:** after one channel-enable write the physical scope stopped replying to all requests while Windows still reported the WinUSB device `Status OK`; restarting/re-enabling the PnP device did not help, and a physical power cycle was required. In response, channel on/off (`DISP`) writes now hide and restore the side menu, and `PollAsync` logs a visible error after three consecutive failures. The scope and app were verified again after the power cycle.
- **40K depth and memory-depth display:** on the physical scope at 40K depth (CH1 off, CH2 enabled, 200 mV/div, 8 ms/div, `Trig'd` 60 Hz), `source=4` returned no data while explicit CH2 reads returned 12,800 points (10 µs/pt). `ReadWaveformBatch` now retries explicit single-channel reads even when the combined read is empty. The WinUI header shows `MEMORY · 20K`/`MEMORY · 40K` only above 4K and the plot readout appends `· 20K depth`/`· 40K depth`; verification covered 20K (6,400 points) and 40K (12,800 points) in the simulator and 40K on the real scope.
- **Full-buffer capture and overview on the physical DSO5072P:** the firmware binary `/dso.exe` (firmware 3.40.0, md5 `bbfe8865905cb9d4e1c1da5ec815cc41`) was inspected to locate the process-memory channel buffers (context pointer global `0x0117DE1C`, buffer table `ctx+0x38`, record-count global `0x00A5C264`, signed 16-bit counts with 64 trailing samples). The complete 20,000-point record at 20K depth and 40,000-point record at 40K depth were read from `/proc/440/mem` and validated against the scope's own screenshot trace (best correlation 0.94 at 20K and 0.96 at 40K at the predicted window offset; a +5 µs horizontal-position key step moved the window by exactly 20 samples at 250 ns/pt). On real 40K hardware, `capture_full_buffer` returned 40,000 CH2 points (10 µs/pt, 400 ms) with on-screen window `[13,601 … 26,400)` in 1.8 s while the scope was running; the scope returned to `Trig'd` after the automatic stop/resume. The WinUI overview was verified on the physical scope (`FULL BUFFER · 40,000 pts · 400 ms · 40K`, `VIEW · 12,800 pts · 128 ms · 3.1× zoom`) via the automatic capture, the **Full buffer** button, and MCP. The simulator overview was also verified at 20K and 40K with viewport click/drag panning and double-click reset.
- **Factory-shell cautions found experimentally:** replies of roughly 8 KB or more to shell commands produced WinUSB endpoint errors (Win32 31) and one shell attempt with a large/timeout-prone command was followed by the scope reverting to default settings; keeping shell replies tiny and moving bulk data through `/tmp` + `0x10` avoided recurrence (the full 4.4 MB `/dso.exe` download over shell + base64 succeeded in 739 six-KB chunks). The full-buffer capture validates the record-count global before reading and never writes to the scope's memory.
