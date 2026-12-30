# MCP guide

Two hosts expose the same 13 tools from `HantekDso.Mcp.ScopeMcpTools`:

| Host | Transport | Endpoint / command | Shares the WinUI connection? |
|---|---|---|---|
| WinUI app (`HantekDso.App`) | Streamable HTTP (stateless, loopback only) | `http://127.0.0.1:5057/mcp` (or the next free port; see the MCP card) | **Yes** — same `ScopeService`, UI updates live |
| CLI (`hantek-dso-mcp`) | stdio | `hantek-dso-mcp mcp [--device auto\|simulator\|<id>]` | No — separate process, opens the scope itself |

Only one process can hold a real scope's USB interface. While the WinUI app is connected to hardware, use its HTTP endpoint; do not start the stdio CLI against the same scope at the same time. Either host can independently run the in-process simulator.

## Client configuration

### Streamable HTTP

Copy the snippet from the app's **Copy config** button (it includes the actual port if 5057 was busy):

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

Some MCP clients use `"type": "streamable-http"` or a `"transport"` object instead; the URL and stateless Streamable HTTP behavior are what matter.

### stdio

Point `command` at the built or published `hantek-dso-mcp.exe`:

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

- `--device auto` tries real USB hardware at startup, but still starts the server if it fails (the error goes to stderr; call `connect_scope` later to retry).
- `--device simulator` connects the synthetic scope immediately.
- Omit `--device` to start disconnected; call `connect_scope`.
- stdout carries only MCP JSON-RPC; logs/diagnostics go to stderr. `probe` and `devices` print human/JSON diagnostics to stdout and are not MCP modes.

## Recommended agent workflow

1. **`scope_status`** — see whether a scope is connected, which transport/simulator, trigger state and any error.
2. **`connect_scope`** — if disconnected: `deviceId: "auto"` for real hardware, `"simulator"` for synthetic signals. Both report `simulated` so results are never confused.
3. **`get_settings`** or **`scope_status`** — inspect channels, timebase, trigger, acquisition, menu.
4. **`set_channel` / `set_trigger` / `set_timebase` / `set_acquisition`** — configure as needed. Changes return the read-back state; key-driven changes return what was actually reached.
5. **`capture_waveform`** — read calibrated time/volts arrays and measurements. For a fresh single-shot:
   - `scope_control(action: "single", waitMs: 8000)`
   - `capture_waveform` (fallback extracts an approximate trace if the stopped scope refuses data)
   - `get_screenshot` for the actual display (menus, banner messages).
6. **`get_screenshot`** — returns a PNG image block plus metadata; useful for visual checks and reading soft-key menus.
7. **`scope_control(action: "run")`** to resume continuous acquisition.

If you change the trigger mode or timebase with `set_*`, the scope may take a second or two for key presses and read-back polling; this is normal.

### Example prompts/recipes

- *"Connect the simulator, set CH1 to 2 V/div, timebase 400 µs/div, trigger CH2 falling at 1.5 V in Normal mode, take a single capture, and report Vpp, frequency, duty cycle and rise time for both channels."*
  1. `connect_scope("simulator")`
  2. `set_channel(channel=1, voltsPerDiv=2.0)`
  3. `set_timebase(secondsPerDiv=0.0004)`
  4. `set_trigger(source="CH2", slope="Falling", levelVolts=1.5, mode="Normal")`
  5. `scope_control(action="single", waitMs=8000)`
  6. `capture_waveform(source="both", maxPoints=600)`
- *"Show me what the scope screen is displaying right now."* → `get_screenshot(savePng=true)` and inspect the returned image/metadata.
- *"Why did nothing capture?"* → `scope_status`, then `get_screenshot` (trigger level/source, stopped state, timebase, or a scope banner such as no trigger).
- *"Make the signals bigger on screen."* → `capture_waveform(includeSamples=false)` to see current `voltsPerDiv`, then lower the idle channel's V/div (for example `set_channel(channel=2, voltsPerDiv=1.0)`) — never present simulator values as real measurements.

## Tool reference

All results are JSON text (pretty-printed) unless noted. Null fields are omitted. Tool failures are MCP errors (`McpException`) with a concise message.

### `scope_status` (read-only)

No parameters. Returns:

```json
{
  "connected": true,
  "state": "Connected",
  "device": { "id": "simulator", "name": "Simulator — DSO5072P", "transport": "Built-in simulator", "simulated": true, "connectedAt": "..." },
  "simulated": true,
  "lastError": null,
  "lastCapture": { "captureId": "cap-0009", "timestamp": "...", "approximate": false },
  "lastScreenshotAt": "...",
  "settings": { "channels": [ ... ], "timebase": { ... }, "trigger": { ... }, "acquisition": { ... }, "math": { ... }, "menu": { ... } },
  "hint": "Connected to the simulator: ..."
}
```

When connected it also performs a settings read (updating the app). `lastError` holds the most recent connection/operation error, if any.

### `list_devices` (read-only)

No parameters. Returns detected `dstusb`/WinUSB transports plus the simulator (`id`, `name`, `transport`, `detail`, `simulated`, `available`) and the current connection if any.

### `connect_scope`

| Parameter | Default | Notes |
|---|---|---|
| `deviceId` | `"auto"` | `"auto"` (real USB: `dstusb` first, then WinUSB), `"simulator"`, or an id from `list_devices` (`dstusb:N`, `winusb:<interface path>`). |

Closes any existing connection first. Returns the same payload as `scope_status` plus the freshly read settings. On failure adds an activity entry, records `lastError`, and raises an MCP error with troubleshooting text (rear USB-B port, driver, or use simulator).

### `disconnect_scope`

No parameters. Releases the transport and clears settings/capture/screenshot. Returns `{ "connected": false, "message": "..." }`.

### `get_settings` (read-only)

| Parameter | Default | Notes |
|---|---|---|
| `includeRawFields` | `false` | Adds `rawFields`: complete name→value map of the 208-byte block (long values for 8-byte fields). |

Settings view fields:

- `channels[]`: `channel`, `enabled`, `voltsPerDiv` (effective at BNC including probe), `rawVoltsPerDiv`, `voltsPerDivIndex`, `probeFactor`, `probeIndex`, `coupling`, `couplingIndex`, `bandwidthLimit20MHz`, `offsetCounts`, `offsetVolts`.
- `timebase`: `index` 0–31, `secondsPerDiv`, `label`, `screenDivisions` (16 with menu shown, 19.2 hidden), `horizontalOffsetSeconds`.
- `trigger`: `state`, `stateValue`, `type`, `typeIndex`, `source`, `sourceIndex`, `mode`, `modeIndex`, `coupling`, `couplingIndex`, `edgeSlope`, `edgeSlopeIndex`, `levelVolts` (CH1/CH2 only), `levelCounts`, `holdoffSeconds`, `frequencyHz` (hardware counter).
- `acquisition`: `mode`, `modeIndex`, `averages` (null unless Average mode), `averagesIndex`, `sampleType`, `sampleTypeIndex`, `memoryDepth`, `memoryDepthValue`.
- `math`: `enabled`, `modeIndex`; `menu`: `menuId`, `sideMenuVisible`.

### `capture_waveform`

| Parameter | Default | Notes |
|---|---|---|
| `source` | `"both"` | `"both"` (source `4`: CH1 + CH2 from the same acquisition); `"ch1"`; `"ch2"`. |
| `maxPoints` | `500` | 16–5000; clamps. Uniformly downsamples each returned `time`/`volts` array. `pointCount` and measurements still reflect the full record. |
| `includeSamples` | `true` | Set `false` for metadata and measurements only. |
| `allowScreenFallback` | `true` | If the scope reports no waveform data (channel off or stopped), fetch/read a screenshot and extract approximate traces (~0.03 div accuracy). |

Response shape:

```json
{
  "captureId": "cap-0006",
  "timestamp": "...",
  "simulated": true,
  "origin": "mcp",
  "approximate": false,
  "composite": false,
  "source": "both",
  "timebase": { "index": 15, "secondsPerDiv": 0.0002, "screenDivisions": 16, "horizontalOffsetSeconds": 0, "note": "..." },
  "channels": [
    {
      "label": "CH1",
      "channel": 1,
      "voltsPerDiv": 1,
      "sampleIntervalSeconds": 1e-6,
      "totalTimeSpanSeconds": 0.003199,
      "pointCount": 3200,
      "measurements": {
        "vpp": 6.0, "vmax": 3.0, "vmin": -3.0, "mean": 0.0006, "rms": 2.071,
        "frequencyHz": 1000.0, "periodSeconds": 0.001, "positiveWidthSeconds": 0.0005,
        "dutyCyclePercent": 50.0, "riseTimeSeconds": 0.000296
      },
      "samples": { "returnedPoints": 500, "time": [ ... ], "volts": [ ... ] }
    }
  ]
}
```

- `time` is in seconds relative to the trigger point (0 s = trigger); the first/last samples span the displayed window (~±8 divisions or ±9.6 when the menu is hidden).
- `origin` is `"mcp"` for normal reads, `"screen-fallback"` when approximate; `approximate: true` flags the fallback. The numbers themselves are not otherwise marked, so always check this flag.
- `composite: true` means the scope did not return all enabled channels in one reply (its free-running/untriggered behavior can alternate CH1-only and CH2-only responses). `capture_waveform` retries up to four reads and combines the channels, or carries forward the most recent trace for a still-missing channel, so `both` normally returns both CH1 and CH2 even in that state. A `note` explains the merge. Treat the two traces as coming from consecutive acquisitions rather than one simultaneous sample clock when `composite` is true; triggering the scope normally restores single-acquisition `composite: false` results.
- `measurements` is omitted when fewer than four samples are available; timing fields (`frequencyHz`, `periodSeconds`, `positiveWidthSeconds`, `dutyCyclePercent`, `riseTimeSeconds`) are omitted for DC/flat traces.
- Errors: not connected, channel off/stopped with fallback disabled or nothing visible on screen, timeouts.

### `get_screenshot`

| Parameter | Default | Notes |
|---|---|---|
| `savePng` | `true` | Also writes a timestamped PNG under `%LOCALAPPDATA%\HantekDso50xx\captures`. |

Returns MCP content blocks:

1. `image` (`mimeType: "image/png"`) — 800×480 framebuffer PNG, base64-encoded in `data` by the MCP SDK (`ImageContentBlock.FromBytes`).
2. `text` — JSON metadata: `width`, `height`, `capturedAt`, `simulated`, `savedPath`, `mimeType`.

The scope's screenshot transfer checksum is intentionally ignored because the live framebuffer can redraw mid-transfer; data length is verified to be exactly 768,000 bytes.

### `scope_control`

| Parameter | Default | Notes |
|---|---|---|
| `action` | *(required)* | `"run"`, `"stop"`, `"single"`, `"autoset"`, `"force_trigger"`, `"trigger_50"`. |
| `waitMs` | `0` | Only used by `"single"`: wait up to `waitMs` (clamped 0–120000) for the scope to reach Stop. |

Returns `action`, `completed`, `stopped`, `waitedMs`, `message`, `triggerState`.

- `run`/`stop` press `CT-RS-KEY` only if a change is needed and poll settings until the expected state (2 s timeout). Both `TRIG-STATE = 0` and `5` count as Stop; a physical DSO5072P reports `5` after single-shot capture.
- `single` arms `CT-SINGLESEQ-KEY`. With `waitMs > 0` it polls until the scope is stopped; a trigger timeout returns `completed: false, stopped: false` with an explanatory `message` (the capture stays armed). With `waitMs = 0` it returns after the scope publishes the new trigger state (about 150 ms on real USB) instead of blocking. On real hardware the stopped scope then refuses waveform reads, so the next `capture_waveform` with `allowScreenFallback=true` returns `approximate: true`, `origin: "screen-fallback"`.
- `autoset`, `force_trigger`, `trigger_50` send `CT-AUTOSET-KEY`, `TG-FORCE-KEY`, `TG-PHALF-KEY`.

### `set_channel`

| Parameter | Notes |
|---|---|
| `channel` | 1 or 2 (required). |
| `enabled` | Turn channel on/off. |
| `voltsPerDiv` | **Effective** V/div at the BNC including probe (e.g. `1.0`). Snaps to the nearest 1-2-5 step (indexes 1–12). |
| `coupling` | `"DC"`, `"AC"`, `"GND"`. |
| `probe` | `1`, `10`, `100`, `1000`. When changed without `voltsPerDiv`, the effective V/div is preserved by choosing the nearest raw step. |
| `bandwidthLimit20MHz` | Boolean. |
| `offsetVolts` | Screen offset in volts; positive moves the trace up. Converted to counts = round(volts × 25 / effectiveVdiv), clamped ±250. |

At least one optional parameter is required. Returns `applied`, the updated channel view and full `settings`. Uses only verified-safe 0x11 fields; the service reads current settings, modifies only these fields, writes and re-syncs.

### `set_trigger`

| Parameter | Notes |
|---|---|
| `type` | `Edge`, `Video`, `Pulse`, `Slope`, `Overtime`, `Alternate` (`TRIG-TYPE`). |
| `source` | `CH1`, `CH2`, `EXT`, `EXT/5`, `AC50` (`TRIG-SRC`). |
| `mode` | `Auto`, `Normal` — applied via Trigger menu / `FN-4` soft key because 0x11 ignores `TRIG-MODE`. |
| `coupling` | `DC`, `AC`, `Noise reject`, `HF reject`, `LF reject`. |
| `slope` | `Rising`, `Falling` (edge slope). |
| `levelVolts` | Trigger level on CH1/CH2 only; converted to counts via `VPOS = round(volts×25/Vdiv + POS)`, clamped ±250. Rejected if the resulting source is not CH1/CH2. |
| `holdoffSeconds` | `0` (off) or 100 ns–10 s; stored in picoseconds in `TRIG-HOLDTIME` (signed 64-bit). |

At least one optional parameter is required. Returns `applied`, the updated `trigger` view and full `settings`. Type, source, coupling, slope, level and holdoff are written with 0x11 if provided; mode is changed afterwards with keys. Menu visibility is restored afterwards.

### `set_timebase`

| Parameter | Notes |
|---|---|
| `secondsPerDiv` | Positive value; snapped to the nearest of 32 steps from 2 ns/div to 40 s/div. |
| `index` | 0–31; takes precedence if supplied. |

Uses `HZ-TBADD-KEY`/`HZ-TBSUB-KEY` key stepping (command 0x11 ignores `HORIZ-TB`). Returns `requested`, `reached` (`index`, `secondsPerDiv`, `label`) and `settings`. If the scope refuses steps (limits/dropped keys), `reached` shows the final read-back rather than claiming the request succeeded.

### `set_acquisition`

| Parameter | Notes |
|---|---|
| `mode` | `Normal`, `Peak detect`, `Average`. |
| `averages` | `4`, `8`, `16`, `32`, `64`, `128`, `256`; only valid when the resulting mode is Average (after applying `mode` in the same call). |
| `memoryDepth` | `4K`, `20K`, `40K`. Hardware can refuse 40K while both channels are on. |

Mode, averages and depth use Acquire-menu key presses (`MENU-ACQUIRE-KEY`, `FN-2`, `FN-3`, `FN-5`) because direct 0x11 depth writes can crash the scope. Returns `acquisition` and `settings`; throws if the scope does not reach the requested mode/averages/depth.

### `press_key`

| Parameter | Notes |
|---|---|
| `key` | Key name from `keyprotocol.inf` (e.g. `CT-RS-KEY`, `CT-SINGLESEQ-KEY`, `CT-AUTOSET-KEY`, `TG-FORCE-KEY`, `HZ-TBADD-KEY`, `VT-CH1-VBADD-KEY`, `FN-0-KEY`…`FN-6-KEY`) or code `0–48`. The `-KEY` suffix may be omitted and case is ignored. |

Returns `pressed` (`code`, `name`, `description`), `menuId`, `triggerState`, and `settings`. Soft keys 1–6 act on the currently open menu; check `menu.menuId` or `get_screenshot` first. Prefer the dedicated tools for routine work. `CT-DS-KEY` resets the scope's setup; use deliberately.

## Error behavior and safety

- Tools report expected errors as MCP tool errors with the underlying message (no stack traces): not connected, unknown device/id, invalid enum/range, no waveform data, transfer checksum mismatch, key/menu timeouts, etc.
- The client prevents unsafe writes: `set_channel` and `set_trigger` can only touch the verified-safe 0x11 fields; timebase/depth/averages/trigger-mode always go through keys. There is **no** MCP tool for arbitrary `WriteSettings`, factory shell commands, calibration data, or firmware/debug commands.
- `set_channel`/`set_trigger` changes read the live block before writing and re-read after writing, so stale values are never written back. On a physical DSO5072P, `set_channel(offsetVolts=...)`, `set_trigger(levelVolts=...)`, `set_timebase`, `set_trigger(mode=...)` and `set_acquisition(mode/averages)` were exercised with all values restored afterwards.
- The simulator is honest but synthetic: `simulated: true` appears in status/capture/screenshot metadata. Use `--simulator` / `connect_scope("simulator")` for exploration and tests, not for claims about physical signals.
- Real hardware limitations (on-screen record only, stopped-scope fallback, 40K single-channel, unsupported stock deep memory) are inherited from the protocol; see the README's hardware-status section.
