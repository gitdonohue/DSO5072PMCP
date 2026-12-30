# Hantek DSO5000 Scope Workbench + MCP

A **WinUI 3 (C#)** desktop workbench and **Model Context Protocol (MCP)** server for the **Hantek DSO5072P** and other DSO5000P-series oscilloscopes (DSO5072P / DSO5102P / DSO5202P, firmware 3.40.0 protocol). It talks to the scope over the **rear USB-B device port** (`049F:505A`, bulk OUT `0x02`, bulk IN `0x81`).

The app and MCP tools share one live instrument session: an AI agent can configure the scope or capture a waveform over MCP while the WinUI window updates in real time. A built-in DSO5072P simulator exercises the complete protocol, UI and MCP stack without hardware.

![WinUI app connected to the built-in simulator](docs/images/app.png)

## What is included

| Project | What it does |
|---|---|
| `src/HantekDso.Core` | Protocol framing/deframing, 208-byte settings layout, safe settings writes, key-driven settings, waveform/screenshot/file commands, signal measurements, screen-trace fallback, simulator, Hantek `dstusb.sys` and WinUSB transports, measurements, PNG/CSV export, `ScopeService`. |
| `src/HantekDso.Mcp` | The 13 `[McpServerTool]` tools (`ScopeMcpTools`) and activity sink, shared by the app-hosted HTTP server and the stdio CLI. |
| `src/HantekDso.App` | **WinUI 3** workbench (Windows App SDK 2.7): live waveform plot, measurements, scope screen, channel/trigger/acquire/key control panel, activity log, connection card, and an in-process **Streamable HTTP MCP server** on loopback. |
| `src/HantekDso.Cli` | `hantek-dso-mcp` console host: runs the same MCP tools over **stdio**, plus `devices` and `probe` diagnostics. |
| `tests/HantekDso.Core.Tests` | 46 xUnit tests covering framing, settings, conversions, measurements, simulator/client, service workflows, screenshot fallback and MCP tools. |

## Features

- **Real USB transport paths**
  - Hantek's official `dstusb.sys` driver (`\\.\Ezusb-N`, IOCTL `0x22200D` / `0x222012`) — no extra driver replacement needed if Hantek Scope is installed.
  - WinUSB (e.g. installed with Zadig) via native overlapped WinUSB P/Invoke, auto-detecting `049F:505A`.
  - Both transports are compiled and enumerated on Windows; see the hardware-status note below.
- **Built-in simulator** — synthetic DSO5072P with CH1 = 1 kHz / 6 Vpp sine, CH2 = 1 kHz / 3.3 Vpp square (50% duty, +1 V offset), 3,200-point display record, 800×480 rendered scope screen, and simulated front-panel keys. Not labelled as real data anywhere.
- **Safe by design**
  - Live settings writes use only the protocol fields verified as writable on hardware (vertical channels and trigger fields).
  - Timebase, trigger mode, acquire mode, averages and memory depth are changed with front-panel key presses because direct `0x11` writes are ignored or can freeze/crash the scope (depth).
  - Unmapped memory depth values and the factory/debug protocol are never used.
- **Waveform pipeline** — the on-screen record window is read as signed 8-bit counts (25 counts/div), calibrated with the current settings, and measured on the PC (Vpp, Vmax/Vmin, mean, RMS, frequency/period, +width, duty, 10–90% rise). Works with the side menu shown (16 divisions) or hidden (19.2 divisions).
- **Stopped-scope fallback** — the scope refuses waveform reads while stopped. The app can instead extract approximate CH1/CH2 traces from the 800×480 screenshot (labelled `APPROX · SCREEN`), and `Single` automatically captures a fresh screen when needed.
- **Modes and screenshots** — 800×480 RGB565 framebuffer decoded to PNG (no imaging dependency), saved under `%LOCALAPPDATA%\HantekDso50xx\captures`.
- **MCP**
  - In-app Streamable HTTP endpoint `http://127.0.0.1:5057/mcp` (loopback only), started automatically.
  - Standalone stdio mode for clients that only launch command-based servers.
  - 13 tools, structured JSON results, MCP image content for screenshots, and tool-call activity mirrored in the app's Activity panel.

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

## Using the app

- **Connection card** — pick a transport/device, press **Connect**, and read transport, connection time and simulator warnings.
- **Waveform** — dark scope-style graticule with 1-division lines, CH1 (yellow) / CH2 (cyan) traces, ground markers, dashed trigger-level marker, trigger-time cursor, time labels and point/sample-interval badge. The header shows trigger state (`TRIG'D`, `AUTO`, `STOP`, …) and an `APPROX · SCREEN` badge for screenshot-extracted traces.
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
| `capture_waveform` | Calibrated `time`/`volts` arrays (full record downsampled to `maxPoints`), measurements, metadata. `source`: `both`/`ch1`/`ch2`; `allowScreenFallback`. |
| `get_screenshot` | 800×480 PNG as an MCP image content block + JSON metadata; optionally saves to the captures folder. |
| `scope_control` | `run`, `stop`, `single` (with optional `waitMs`), `autoset`, `force_trigger`, `trigger_50`. |
| `set_channel` | Enable, effective V/div, coupling, probe factor, 20 MHz limit, offset in volts. |
| `set_trigger` | Type, source, mode, coupling, edge slope, level in volts, holdoff. |
| `set_timebase` | Request `secondsPerDiv` or `index`; returns the step actually reached. |
| `set_acquisition` | Mode, averages (in Average mode), memory depth (`4K`/`20K`/`40K`). |
| `press_key` | Press any of the 49 named front-panel keys (for operations without a dedicated tool). |

See [docs/MCP.md](docs/MCP.md) for parameters, result shapes, example agent workflows and error behavior.

## Hardware status and limitations (read this before connecting a scope)

- **Protocol source:** the wire protocol is the community reverse-engineered DSO5000P protocol documented by [kooscode/hantek-dso5000p-linux](https://github.com/kooscode/hantek-dso5000p-linux) (MIT). Their upstream notes mark settings, waveform streaming, screenshots, key presses and the `0x11` caveats as hardware-tested on a DSO5102P running firmware 3.40.0.
- **This repository was built without a scope attached.** The simulator, WinUI app, HTTP/stdio MCP, screenshot fallback and measurement paths are exercised end-to-end. The `dstusb.sys` and WinUSB transports were implemented from the documented USB descriptors/IOCTLs and driver analysis, but **have not been validated against physical hardware here**. If the first real connection fails, start with `probe --device auto`, check [docs/WINDOWS_USB.md](docs/WINDOWS_USB.md), and adjust the pipe-index environment variables if needed. Contributions of real-hardware test logs are welcome.
- **On-screen window only:** `capture_waveform` returns the display record (about 3,200 / 6,400 / 12,800 points at 4K / 20K / 40K, spanning 16 or 19.2 divisions). It does not return off-screen deep memory. Full 4K–40K records require the scope's CSV export to a FAT USB stick in the front port using simulated menu keys; that workflow is not implemented here.
- **Stopped scope:** waveform reads usually fail once the scope is stopped. The optional fallback extracts traces from a screenshot (≈0.03 div accuracy, limited to 40 px/div horizontally). It is approximate and flagged as such.
- **Stock memory depths:** 512K/1M/2M are disabled in stock firmware 3.40.0; 40K requires a single channel.
- **Trigger types:** edge triggering is exercised by the simulator. Other trigger types map to settings fields and strings accepted by the settings block, but type-specific soft-key workflows and verification are not implemented beyond the exposed fields.
- **Other DSO5000 models:** DSO5072P / DSO5102P / DSO5202P share the 2-channel DSO5000P protocol. The 4-channel DSO4000/DSO4254C family uses USBTMC/SCPI and is *not* supported by this codebase.

## Documentation

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — components, threading/event flow, protocol layers, safety policy and tests.
- [docs/WINDOWS_USB.md](docs/WINDOWS_USB.md) — drivers, transport details, setup steps and troubleshooting.
- [docs/MCP.md](docs/MCP.md) — tool reference, agent recipes and client configuration.
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — protocol research and dependency attribution.

## License

MIT — see [LICENSE](LICENSE). Protocol documentation and layout files originate from the MIT-licensed `kooscode/hantek-dso5000p-linux` project; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
