# Hantek DSO5000 Scope Workbench + MCP

> [!WARNING]
> This project has only been tested on a **DSO5072P** oscilloscope. Other DSO5000P-series models (such as the DSO5102P and DSO5202P) are expected to be compatible but have not been verified on hardware — use them at your own risk.

A **WinUI 3 (C#)** desktop workbench and **Model Context Protocol (MCP)** server for the **Hantek DSO5072P** and other DSO5000P-series oscilloscopes (DSO5072P / DSO5102P / DSO5202P, firmware 3.40.0 protocol). It talks to the scope over the **rear USB-B device port** (`049F:505A`, bulk OUT `0x02`, bulk IN `0x81`).

The app and MCP tools share one live instrument session: an AI agent can configure the scope or capture a waveform over MCP while the WinUI window updates in real time. A built-in DSO5072P simulator exercises the complete protocol, UI and MCP stack without hardware.

![WinUI app connected to the built-in simulator](docs/images/app.png)

## What is included

| Project | What it does |
|---|---|
| `src/HantekDso.Core` | Protocol framing/deframing, 208-byte settings layout, safe settings writes, key-driven settings, waveform/screenshot/file commands, full-buffer capture (on-screen window + complete deep-memory record), signal measurements, screen-trace fallback, simulator, Hantek `dstusb.sys` and WinUSB transports, PNG/CSV export, `ScopeService`. |
| `src/HantekDso.Mcp` | The 16 `[McpServerTool]` tools (`ScopeMcpTools`) and activity sink, shared by the app-hosted HTTP server and the stdio CLI. |
| `src/HantekDso.App` | **WinUI 3** workbench (Windows App SDK 2.7): live waveform plot with full-buffer overview strip, measurements, scope screen, channel/trigger/acquire/key control panel, activity log, connection card, and an in-process **Streamable HTTP MCP server** on loopback. |
| `src/HantekDso.Cli` | `hantek-dso-mcp` console host: runs the same MCP tools over **stdio**, plus `devices` and `probe` diagnostics. |
| `tests/HantekDso.Core.Tests` | 62 xUnit tests covering framing, settings, conversions, measurements, simulator/client, service workflows, partial/empty combined-read fallback, 20K/40K display record density, full-buffer capture/window slicing, cached last-capture reads, SVG/PNG capture rendering, screenshot fallback and MCP tools. |
| `tools/windows/winusb` | Optional elevated PowerShell helper that builds/signs a local WinUSB INF package and binds the scope when Hantek's `dstusb.sys` cannot load (the path used on the validation machine). |

## Features

- **Real USB transport paths**
  - Hantek's official `dstusb.sys` driver (`\\.\Ezusb-N`, IOCTL `0x22200D` / `0x222012`) — no extra driver replacement needed if Hantek Scope is installed.
  - WinUSB (e.g. installed with Zadig, or the helper in `tools/windows/winusb`) via native overlapped WinUSB P/Invoke, auto-detecting `049F:505A`.
  - The **WinUSB path is validated on a physical DSO5072P**; the `dstusb` path is implemented from the driver analysis but did not load on the Windows 11 test machine (VBS/HVCI) — see the hardware-validation section below.
- **Built-in simulator** — synthetic DSO5072P with CH1 = 1 kHz / 6 Vpp sine, CH2 = 1 kHz / 3.3 Vpp square (50% duty, +1 V offset), 4K/20K/40K synthetic records (the display window is a slice of the full record), 800×480 rendered scope screen, and simulated front-panel keys. Not labelled as real data anywhere.
- **Safe by design**
  - Live settings writes use only the protocol fields verified as writable on hardware (vertical channels and trigger fields).
  - Timebase, trigger mode, acquire mode, averages and memory depth are changed with front-panel key presses because direct `0x11` writes are ignored or can freeze/crash the scope (depth).
  - Unmapped memory depth values are never used.
  - Full-buffer capture on real hardware is the only place the factory shell is used, and only with read-only operations (`pidof`, `dd if=/proc/<pid>/mem` of the scope application's channel buffers into `/tmp`, and `rm -f` of those two temporary files) after validating that the firmware's record-count address matches the expected 4K/20K/40K length. No factory writes, calibration access or arbitrary commands are issued; unsupported firmware gets a clear error and is left untouched.
- **Waveform pipeline** — the on-screen record window is read as signed 8-bit counts (25 counts/div), calibrated with the current settings, and measured on the PC (Vpp, Vmax/Vmin, mean, RMS, frequency/period, +width, duty, 10–90% rise). Works with the side menu shown (16 divisions) or hidden (19.2 divisions).
- **Full-buffer overview (memory depth above 4K)** — at 20K/40K depth the scope holds 20,000/40,000 points per channel while the screen shows only 6,400/12,800 of them. The app automatically captures the complete record when the depth becomes 20K or 40K (and via the **Full buffer** button), then shows a compact **FULL BUFFER** strip under the main plot with the whole record and a highlighted box around the scope's on-screen window. Click/drag the box to pan the main plot through the full buffer (`FULL-BUFFER VIEW`); double-click to return to the live scope window. Hardware captures take about 1.5–3 s because acquisition is briefly stopped and resumed; the simulator does the same flow instantly.
- **Stopped-scope fallback** — the scope refuses waveform reads while stopped. The app can instead extract approximate CH1/CH2 traces from the 800×480 screenshot (labelled `APPROX · SCREEN`), and `Single` automatically captures a fresh screen when needed.
- **Modes and screenshots** — 800×480 RGB565 framebuffer decoded to PNG (no imaging dependency), saved under `%LOCALAPPDATA%\HantekDso50xx\captures`.
- **MCP**
  - In-app Streamable HTTP endpoint `http://127.0.0.1:5057/mcp` (loopback only), started automatically.
  - Standalone stdio mode for clients that only launch command-based servers.
  - 16 tools, structured JSON results, MCP image content for screenshots and rendered captures, and tool-call activity mirrored in the app's Activity panel. `get_last_capture` re-reads the cached last waveform or full-buffer snapshot without touching the scope, and `render_last_capture` renders it as a scope-style SVG or PNG image.

## Requirements

- Windows 10 1809+ or Windows 11, x64.
- [.NET 10 SDK](https://dotnet.microsoft.com/) (built with SDK 10/11) and the **Windows App SDK 2.7 runtime** for running the framework-dependent WinUI app. The runtime is preinstalled on many Windows 11 systems; the app's output folder also includes the Windows App SDK bootstrap DLLs.
- For real hardware: a Hantek DSO5000P-series scope on its **rear USB-B (device) port**, plus the Hantek DSO5000P USB driver **or** WinUSB bound to the device. See [docs/WINDOWS_USB.md](docs/WINDOWS_USB.md).

## Quick start

```powershell
# From the repository root
dotnet build HantekDso50xx.sln -c Debug

# Run the WinUI app with the simulator (recommended for a first look)
dotnet run --project src\HantekDso.App -- --simulator

# Run the tests
dotnet test tests\HantekDso.Core.Tests

# Headless probe of the simulator + MCP stdio server smoke test
dotnet run --project src\HantekDso.Cli -- probe --device simulator
dotnet run --project src\HantekDso.Cli -- mcp --device simulator
```

To use real hardware, launch the app without `--simulator`, select **Auto-detect USB** (or a detected USB device) and press **Connect**. If no real scope is detected, the app starts disconnected with **Simulator · DSO5072P** preselected so one click connects the demo source.

### App options

| Option / environment variable | Effect |
|---|---|
| `--simulator` or `HANTEK_DSO_SIMULATOR=1` | Automatically connect the simulator on launch. |
| `--mcp-port <port>` or `HANTEK_DSO_MCP_PORT=<port>` | Preferred MCP HTTP port (default `5057`). Without an explicit port the app tries the next ports if `5057` is busy and shows the actual URL. |
| `HANTEK_DSO_PIPE_OUT`, `HANTEK_DSO_PIPE_IN` | Override the `dstusb.sys` pipe indexes (defaults `0` = OUT, `1` = IN) if a hardware revision numbers the pipes differently. |

### Publish (optional)

```powershell
dotnet publish src\HantekDso.App\HantekDso.App.csproj -c Release -r win-x64 --self-contained false -o publish\HantekDso.App
dotnet publish src\HantekDso.Cli\HantekDso.Cli.csproj -c Release -r win-x64 --self-contained false -o publish\HantekDso.Cli
```

The app project copies its compiled XAML (`.xbf`) and resource index (`.pri`) into the publish folder automatically (unpackaged WinUI needs these beside the executable). The published WinUI executable was smoke-tested against the simulator.

### Microsoft Store package

The Store identity reserved in Partner Center as **DSO5000 Scope Workbench** (Store ID `9NX0P8N01WK7`) lives in `src\HantekDso.App\Package.appxmanifest`, with tile assets under `src\HantekDso.App\Assets`. To build the self-contained x64 MSIX that matches it:

```powershell
pwsh -File tools\store\publish-store.ps1
```

This publishes the app with `StorePackage=true` (`WindowsPackageType=MSIX`, self-contained .NET and Windows App SDK) and writes an unsigned `.msix` under `artifacts\store\msix`, ready to upload on the Partner Center Packages page. Partner Center re-signs Store packages during certification. The tile/splash PNGs can be regenerated from the app icon with `tools\store\Generate-StoreAssets.ps1`.

The app's privacy policy is in [PRIVACY.md](PRIVACY.md).

## Using the app

- **Connection card** — pick a transport/device, press **Connect**, and read transport, connection time and simulator warnings.
- **Waveform** — dark scope-style graticule with 1-division lines, CH1 (yellow) / CH2 (cyan) traces, ground markers, dashed trigger-level marker, trigger-time cursor, time labels and point/sample-interval badge. The header shows trigger state (`TRIG'D`, `AUTO`, `STOP`, …), `APPROX · SCREEN` for screenshot-extracted traces, `MERGED READS` for combined partial replies, and a **`MEMORY · 20K` / `MEMORY · 40K`** badge whenever the memory depth is above 4K (the plot's bottom-right readout also gains `· 20K depth` / `· 40K depth`). At 20K/40K the scope's displayed window contains 400/800 points per division (6,400/12,800 points over 16 divisions, or 7,680/15,360 with the menu hidden).
- **Full-buffer overview** — when memory depth is 20K or 40K, a smaller **FULL BUFFER** strip appears below the waveform (height 92 px, e.g. `FULL BUFFER · 40,000 pts · 400 ms · 40K` / `VIEW · 12,800 pts · 128 ms · 3.1× zoom`). It draws the entire captured record with a solid viewport box (the main plot's current slice, by default the scope's on-screen window) and a dashed outline marking the scope window. Click or drag the box to pan the main plot through the full record; double-click anywhere on the strip to return to the live window. **Full buffer** in the waveform header captures a fresh full record; it is also captured automatically on connect and after changing depth to 20K/40K (so MCP `set_acquisition` changes show up in the UI within a second).
- **Measurements** — Vpp, frequency, RMS, mean, duty cycle and 10–90% rise time for CH1 or CH2, computed on the full waveform, not the display subsample.
- **Scope screen** — last 800×480 screen capture; **Refresh** reads a fresh framebuffer from the scope.
- **Activity** — timestamped connection, control, capture, setting and MCP tool events (newest first).
- **Instrument Control** (right panel)
  - **Channels** — enable, effective V/div (including probe factor), probe attenuation, coupling, 20 MHz bandwidth limit, screen offset ±1 div / center.
  - **Trigger** — mode, source, type, edge slope, coupling, level in volts, state and hardware frequency counter.
  - **Acquire** — 32-step timebase (2 ns/div … 40 s/div), acquire mode, averages, memory depth, side-menu visibility, plus display-window info.
  - **Keys** — all 49 named front-panel keys with descriptions, a **Press** button, context (open menu ID / side menu) and common shortcuts.
- **Quick Control** — Run/Stop, Single, Autoset, Force trigger, Trigger 50%, Capture screen.
- **MCP Server** — start/stop the loopback HTTP server, copy its URL, or copy a ready-to-paste client config snippet.

Closing the window stops the MCP server, releases the scope and exits cleanly.

## MCP

### In-app Streamable HTTP (default)

While the WinUI app is running, the MCP endpoint is:

```
http://127.0.0.1:5057/mcp
```

It is bound to loopback only and shares the app's `ScopeService`, so the scope connection, captures and settings are visible in the UI simultaneously.

```json
{
  "mcpServers": {
    "hantek-dso": {
      "type": "http",
      "url": "http://127.0.0.1:5057/mcp"
    }
  }
}
```

Use the **Copy config** button in the app to copy this with the actual port. The exact JSON shape varies slightly between MCP clients (`type: "http"` vs `"streamable-http"`); the endpoint is stateless Streamable HTTP.

### Stdio MCP server (CLI)

For clients that launch a process over stdio:

```json
{
  "mcpServers": {
    "hantek-dso": {
      "command": "C:\\Projects\\HantekDSO50xxMCP\\src\\HantekDso.Cli\\bin\\Debug\\net10.0\\hantek-dso-mcp.exe",
      "args": ["mcp", "--device", "auto"]
    }
  }
}
```

Use `"simulator"` instead of `"auto"` for a hardware-free demo, or omit `--device` and call `connect_scope` later. stdout is reserved for MCP JSON-RPC; diagnostics go to stderr.

> **One owner per real scope:** the USB interface can only be held by one program. Either use the app's HTTP MCP endpoint while the app is open, **or** run the CLI against real hardware — not both at once. The simulator is in-process per host, so each can run its own.

### Tools

| Tool | Purpose |
|---|---|
| `scope_status` | Connection state, transport, trigger/timebase summary, latest capture, last error. Start here. |
| `list_devices` | Detected USB transports/devices and the simulator. |
| `connect_scope` | Connect with `deviceId` = `auto`, `simulator`, or an id from `list_devices`. |
| `disconnect_scope` | Release the scope/simulator. |
| `get_settings` | Channels, timebase, trigger, acquisition, menu state; optional `includeRawFields=true` for all 208-byte fields. |
| `capture_waveform` | Calibrated `time`/`volts` arrays (on-screen window downsampled to `maxPoints`), measurements, metadata. `source`: `both`/`ch1`/`ch2`; `allowScreenFallback`. |
| `capture_full_buffer` | Complete deep-memory record (4,000 / 20,000 / 40,000 pts per channel) + on-screen window index range; briefly stops/resumes real hardware (firmware 3.40.0). |
| `get_last_capture` | Read-only: return the cached last display-window snapshot (`which="waveform"`) or full-buffer snapshot (`which="full_buffer"`) with optional downsampled samples, without contacting the scope. |
| `render_last_capture` | Read-only: render the cached waveform or full-buffer snapshot as a scope-style **PNG** (MCP image block + metadata) or **SVG** (metadata + markup), optionally saved under the captures folder; no device I/O. |
| `get_screenshot` | 800×480 PNG as an MCP image content block + JSON metadata; optionally saves to the captures folder. |
| `scope_control` | `run`, `stop`, `single` (with optional `waitMs`), `autoset`, `force_trigger`, `trigger_50`. |
| `set_channel` | Enable, effective V/div, coupling, probe factor, 20 MHz limit, offset in volts. |
| `set_trigger` | Type, source, mode, coupling, edge slope, level in volts, holdoff. |
| `set_timebase` | Request `secondsPerDiv` or `index`; returns the step actually reached. |
| `set_acquisition` | Mode, averages (in Average mode), memory depth (`4K`/`20K`/`40K`). |
| `press_key` | Press any of the 49 named front-panel keys (for operations without a dedicated tool). |

See [docs/MCP.md](docs/MCP.md) for parameters, result shapes, example agent workflows and error behavior.

## Hardware validation and limitations

### Validated on a physical DSO5072P

A real **DSO5072P** was connected to its rear USB-B port on Windows 11 (build 26300) and driven through **WinUSB** by this app and CLI:

- **Enumeration and settings:** `049F:505A` opened over WinUSB; the 208-byte settings block decoded correctly and matched the scope's front panel: CH1 `100 mV/div` (VB index 3, 10× probe), CH2 `200 mV/div` (index 4, 10×), `2 ms/div`, side menu hidden (19.2 divisions), trigger CH2 falling / Noise reject / `176 mV`, hardware counter `60 Hz`, TRIG-STATE `Trig'd`.
- **Waveform and screen reads:** both channels read as a 3,840-point display record with calibrated time/volts arrays and measurements; the 800×480 screenshot decoded to PNG and visually matched the settings. `hantek-dso-mcp probe --device auto` and the WinUI app auto-connected and displayed the live data.
- **Safe writes (0x11):** CH1 offset changed `−72 → −47 → −72` counts and trigger level `176 mV → 200 mV → 176 mV`, each verified by settings read-back and confirmed restored.
- **Key-driven changes:** timebase `2 ms/div → 800 µs/div → 2 ms/div` (indices 18→17→18) via `HZ-TBSUB/TBADD`; trigger mode `Auto → Normal → Auto` through the Trigger menu and `FN-4`; acquire mode `Normal → Average (16×) → Normal` through the Acquire menu and soft keys. Menu visibility and all original settings were restored.
- **Single-shot and fallback:** `scope_control(single)` armed the scope and observed it stop; waveform reads were then refused, so `capture_waveform` fell back to screenshot trace extraction (`approximate: true`) and displayed the `APPROX · SCREEN` UI state. `Run` resumed live acquisition. The WinUI **Single** and **Run** buttons were exercised through UI Automation on the real scope and the MCP HTTP endpoint was used for the same operations.
- **40K memory depth on hardware:** with the scope set to 40K depth, CH1 off, CH2 at 200 mV/div and 8 ms/div (trigger CH2 0.000 V, `Trig'd`, 60 Hz), the combined all-channels waveform request reported no data. Explicit CH2 single-channel reads succeeded and returned **12,800-point** records (10 µs/pt, ~128 ms span). The app shows `MEMORY · 40K` in the waveform header and `12,800 pts · 10 µs/pt · 40K depth` in the plot, verified on the physical scope.
- **Full 40K buffer on hardware:** with the physical DSO5072P running at 40K depth, 8 ms/div, CH2 only, `capture_full_buffer` read the complete **40,000-point** CH2 record (10 µs/pt, 400 ms) and the on-screen window range `[13,601 … 26,400)` (12,800 points, 128 ms) in **1.8 s** while briefly stopping and resuming acquisition (trigger state returned to `Trig'd`). The WinUI overview strip shows `FULL BUFFER · 40,000 pts · 400 ms · 40K` and `VIEW · 12,800 pts · 128 ms · 3.1× zoom`; the **Full buffer** button and MCP `capture_full_buffer` both refreshed it. The recorded slice was checked against the scope's screenshot at 20K and 40K (correlation 0.94–0.96 at the predicted window offset, and a +5 µs HORIZ-TRIGTIME step shifted the window by exactly 20 samples at 250 ns/pt).
- **No calibrated signal source was attached.** The real-device traces were ambient 60 Hz pickup/noise, so these checks validate transport, parsing, calibration consistency, control flows and fallback behavior — not oscilloscope accuracy against a reference generator.

![DSO5072P connected over WinUSB](docs/images/app-real.png)

*Live ambient pickup from the real DSO5072P over WinUSB.*

![Single-shot fallback on the real DSO5072P](docs/images/app-real-single.png)

*After Single, the scope reports Stop and refuses waveform data; the plot shows the approximate screen-extracted trace, clearly badged.*

![Full-buffer overview on the real DSO5072P at 40K depth](docs/images/app-real-fullbuffer.png)

*At 40K depth the smaller FULL BUFFER strip shows the complete 40,000-point (400 ms) record; the highlighted box marks the 12,800-point (128 ms) on-screen window.*

Several hardware-only quirks were found and fixed during this validation:

1. After Single, the DSO5072P reports `TRIG-STATE = 5` (not 0). Both `0` and `5` are Stop states; `ScopeSettings.IsStopped` now treats both as stopped.
2. Soft keys (`FN-1…FN-6`) are ignored while the side menu is hidden, and key-updated settings need the full ~300 ms read-back settle. Key-driven setters now re-show the relevant menu before pressing soft keys, avoid retoggling an already-active menu, restore prior visibility, and wait the full settle time.
3. The scope can answer an "all channels" waveform read with **only one channel at a time**, varying from read to read (seen on a triggered scope too, not just free-running Auto). A single-channel request with no newly queued frame is answered with just `0x82 03 <ch>` (no END frame), so it must be treated as an immediate "no new data" and retried. The app now requests any missing enabled channel explicitly, retrying briefly for the next queued frame, and combines the traces into a dual-channel snapshot flagged `composite` / **MERGED READS** (falling back to a recent trace if one channel is still missing), instead of replacing the plot with whichever single channel came back last. A complete combined reply still returns `composite: false`.
4. `get_screenshot` previously put raw PNG bytes in the MCP image block's base64 `data` field; strict MCP clients rejected it. It now uses the SDK's `ImageContentBlock.FromBytes` encoder and was re-validated through the MCP gateway.
5. One physical DSO5072P froze completely (screen and USB; Windows still showed the WinUSB device healthy, but every request timed out until a power cycle) soon after a `0x11` channel-enable write while an on-screen side menu was open. Upstream documents similar freezes for channel-enable writes with Save/Recall or Acquire menus open. Channel on/off changes now temporarily hide the scope's side menu with `FN-0` for the `0x11` write and restore it afterwards. If the scope still stops answering, live polling now records a visible **“Scope stopped responding”** activity error after three failures; power-cycle the scope, then reconnect.
6. The USB waveform command only returns the display window, and the scope's CSV export of the full buffer needs a FAT USB stick in its front port. Full-buffer capture instead freezes the acquisition with the Run/Stop key, reads the scope application's (`dso.exe`, firmware 3.40.0) channel buffer pointers from `/proc/<pid>/mem` through the read-only shell (`dd` to a `/tmp` file, then normal `0x10` file download, then `rm`), and resumes Run. Shell replies were kept small (a few hundred bytes) because replies of ~8 KB or more caused USB endpoint errors; the buffer transfer therefore goes through the `/tmp` file and the verified `0x10` file reader.

### Driver note (WinUSB vs Hantek `dstusb.sys`)

On the validation machine, Hantek's official `dstusb` driver (3.4.7.000, from Hantek's Win11 driver package) installed and bound to the device but **failed to load** with VBS/HVCI enabled (`CM_PROB_DRIVER_FAILED_LOAD` / `0xC000026C`, problem code 39). The scope was therefore bound to Microsoft's inbox **WinUSB** driver using a locally signed WinUSB INF package (see [docs/WINDOWS_USB.md](docs/WINDOWS_USB.md) and `tools/windows/winusb`). The `WinUsbTransport` is hardware-validated; the `DstUsbTransport` code path (`\\.\Ezusb-N`, IOCTL `0x22200D`/`0x222012`) remains implemented from the driver analysis but has **not** been exercised against physical hardware. If you install Hantek's driver successfully on a system without this conflict, start with `probe --device auto` and the pipe-index overrides described in the USB guide.

### Remaining limitations

- **Live reads return the on-screen window:** `capture_waveform` returns the display record (about 3,200 / 6,400 / 12,800 points at 4K / 20K / 40K, spanning 16 or 19.2 divisions). The complete 4K–40K record is returned by `capture_full_buffer` / the **Full buffer** overview. On physical hardware, full-buffer capture is calibrated for stock firmware **3.40.0** and verifies the process's record-count global matches the depth; other firmware builds fail cleanly with an explanatory error rather than reading wrong memory. It also briefly stops acquisition (about 1.5–3 s), so the overview is a snapshot taken on connect/depth change/button press, not a continuous 60 Hz stream.
- **Full-buffer overview trigger:** the overview strip is shown only for memory depths above 4K (20K/40K) and only after a full-buffer capture matching the current depth; at 4K the main plot shows the on-screen window only.
- **Stopped scope fallback is approximate:** traces are extracted from screenshot pixels (≈0.03 div accuracy, limited to 40 px/div horizontally) and are flagged `approximate: true` / `APPROX · SCREEN`.
- **Memory depth beyond 4K** was not changed on the real scope during validation because cycling depth with both channels enabled risks landing on 40K (single-channel only); the key workflow is covered by simulator tests. Stock firmware disables 512K/1M/2M.
- **Trigger types beyond Edge** are mapped to settings fields but their type-specific menu workflows were not exercised on hardware. `autoset`, `force_trigger` and `trigger_50` were not exercised on the physical scope either; simulator tests cover their command paths.
- **Other DSO5000 models:** DSO5072P / DSO5102P / DSO5202P share the 2-channel DSO5000P protocol. The 4-channel DSO4000/DSO4254C family uses USBTMC/SCPI and is *not* supported by this codebase.

## Documentation

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — components, threading/event flow, protocol layers, safety policy and tests.
- [docs/WINDOWS_USB.md](docs/WINDOWS_USB.md) — drivers, transport details, setup steps and troubleshooting.
- [docs/MCP.md](docs/MCP.md) — tool reference, agent recipes and client configuration.
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — protocol research and dependency attribution.

## License

MIT — see [LICENSE](LICENSE). Protocol documentation and layout files originate from the MIT-licensed `kooscode/hantek-dso5000p-linux` project; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
