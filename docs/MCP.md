# MCP guide

Two hosts expose the same 16 tools from `HantekDso.Mcp.ScopeMcpTools`:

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
7. **`capture_full_buffer`** — when memory depth is 20K/40K (or any stock depth) and you need the whole acquisition record rather than only the on-screen window. On real hardware this briefly stops and resumes the scope (about 1.5–3 s); on the simulator it is instant.
8. **`scope_control(action: "run")`** to resume continuous acquisition.

The service keeps the most recent display-window snapshot (`LastCapture`, also refreshed by the app's live polling) and the most recent full-buffer snapshot (`LastFullBuffer`) in memory. Any time after a capture, **`get_last_capture`** can re-read either snapshot (samples/metadata, downsampled on request) without contacting the scope or changing its state, and **`render_last_capture`** renders either snapshot as a scope-style PNG (image block) or SVG without device I/O. A new capture of that kind replaces it, and connecting/disconnecting clears the caches; `scope_status` shows both cached capture IDs.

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
  "lastFullBuffer": {
    "captureId": "full-0015", "timestamp": "...", "memoryDepth": "20K",
    "recordPoints": 20000, "windowStartIndex": 6800, "windowPointCount": 6400,
    "channels": ["CH1", "CH2"]
  },
  "lastScreenshotAt": "...",
  "settings": { "channels": [ ... ], "timebase": { ... }, "trigger": { ... }, "acquisition": { ... }, "math": { ... }, "menu": { ... } },
  "hint": "Connected to the simulator: ..."
}
```

When connected it also performs a settings read (updating the app). `lastFullBuffer` is omitted until a full-buffer capture exists (`capture_full_buffer` or the app's automatic/manual capture). `lastError` holds the most recent connection/operation error, if any.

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
  "memoryDepth": "4K",
  "memoryDepthValue": 0,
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
- `memoryDepth` / `memoryDepthValue` echo the scope's acquisition depth (`4K`/`0`, `20K`/`2`, `40K`/`4`). At 20K/40K the display window contains proportionally more points per division (6,400/12,800 at 16 divisions, 7,680/15,360 with the menu hidden).
- `origin` is `"mcp"` for normal reads, `"screen-fallback"` when approximate; `approximate: true` flags the fallback. The numbers themselves are not otherwise marked, so always check this flag.
- `composite: true` means the scope did not return all enabled channels in one reply (observed when the scope returns CH1-only and CH2-only responses instead of a combined acquisition). `capture_waveform` requests any missing channel explicitly (retrying briefly for the next display frame) and combines the traces, or carries forward the most recent trace for a still-missing channel, so `both` returns both CH1 and CH2 even in that state. A `note` explains the merge. Treat the two traces as coming from consecutive acquisitions rather than one simultaneous sample clock when `composite` is true; a complete combined reply returns `composite: false`.
- `measurements` is omitted when fewer than four samples are available; timing fields (`frequencyHz`, `periodSeconds`, `positiveWidthSeconds`, `dutyCyclePercent`, `riseTimeSeconds`) are omitted for DC/flat traces.
- Errors: not connected, channel off/stopped with fallback disabled or nothing visible on screen, timeouts.

### `capture_full_buffer`

Reads the complete deep-memory acquisition record instead of only the on-screen window. The overview strip in the app uses the same service call.

| Parameter | Default | Notes |
|---|---|---|
| `maxPoints` | `1000` | 16–20000; clamps. Uniformly downsamples each channel's returned `time`/`volts` arrays. `pointCount` and measurements always use the full record. |
| `includeSamples` | `true` | Set `false` for metadata and measurements only. |

Response shape:

```json
{
  "captureId": "full-0015",
  "timestamp": "...",
  "simulated": true,
  "origin": "mcp",
  "memoryDepth": "20K",
  "memoryDepthValue": 2,
  "recordPoints": 20000,
  "sampleIntervalSeconds": 5e-7,
  "recordDurationSeconds": 0.01,
  "timebase": {
    "index": 15, "secondsPerDiv": 0.0002, "screenDivisions": 16,
    "horizontalOffsetSeconds": 0, "label": "200 µs/div", "note": "..."
  },
  "onScreenWindow": {
    "startIndex": 6800, "pointCount": 6400,
    "startTimeSeconds": -0.0016, "endTimeSeconds": 0.0015995,
    "startFraction": 0.34, "widthFraction": 0.32
  },
  "channels": [
    {
      "label": "CH1", "channel": 1, "voltsPerDiv": 1, "sampleIntervalSeconds": 5e-7,
      "totalTimeSpanSeconds": 0.0099995, "pointCount": 20000,
      "measurements": { "vpp": 6.0, "frequencyHz": 1000.0, "...": "..." },
      "samples": { "returnedPoints": 1000, "time": [ ... ], "volts": [ ... ] }
    }
  ],
  "note": "Simulated full record; the synthetic display window is a slice of this buffer."
}
```

- Record lengths are 4,000 / 20,000 / 40,000 points at 4K / 20K / 40K depth (stock firmware), spanning 50 divisions around the trigger. `time` is relative to the trigger point (0 s = trigger at `recordPoints / 2`); the trigger is at the centre of the full record.
- `onScreenWindow` locates the scope's displayed window inside the full record: `startIndex`/`pointCount` are sample indices, `startTimeSeconds`/`endTimeSeconds` are relative to the trigger, and `startFraction`/`widthFraction` are fractions of the full record. `startIndex = round((recordPoints − windowPoints)/2 + HORIZ-TRIGTIME / sampleInterval)`.
- **Simulator:** returns the synthetic full record its USB window is sliced from; no state disruption.
- **Real hardware:** calibrated for stock DSO5000P firmware **3.40.0** (validated on a DSO5072P). If the scope is running, it is stopped with the Run/Stop key, `dso.exe`'s channel buffers are read from `/proc/<pid>/mem` through the factory shell's read-only commands (`pidof`, `dd` into `/tmp`, then the normal checksummed file-read command, then `rm` of those temporary files), and acquisition is resumed when the function returns. Already-stopped scopes stay stopped. It takes about 1.5–3 s for a 40K single-channel record. The record-count global is validated against the depth first; a different firmware build fails with a clear "calibrated for stock DSO5000P firmware 3.40.0" error without reading memory. To use this on hardware, the scope must have one or two channels enabled; 40K requires a single channel as usual.
- Errors: not connected, unsupported depth/firmware, no enabled channels, scope did not stop/resume, shell/file transfer failure (temporary files are removed on a best-effort basis).

### `get_last_capture` (read-only)

Returns the samples and metadata of a capture already stored in the app's memory — **no USB, shell or screenshot traffic and no state change**. Useful for an agent that wants to re-examine the last capture (for example at a different `maxPoints`) without triggering a new acquisition or waking a stopped scope.

| Parameter | Default | Notes |
|---|---|---|
| `which` | `"waveform"` | `"waveform"` returns the cached display-window snapshot (`LastCapture`, from `capture_waveform` or live UI polling; check `approximate`). `"full_buffer"` returns the cached complete deep-memory record (`LastFullBuffer`, from `capture_full_buffer` or the app's overview; aliases `full`, `buffer`, `overview` are accepted). |
| `maxPoints` | per kind | Waveform: 500 (clamped 16–5000). Full buffer: 1000 (clamped 16–20000). Uniformly downsamples the returned `time`/`volts` arrays; `pointCount` and measurements still use the full stored record. |
| `includeSamples` | `true` | Set `false` for metadata and measurements only. |

The response has the same shape as the corresponding capture tool — `capture_waveform` for `"waveform"`, `capture_full_buffer` for `"full_buffer"` — with an added `"cached": true` field (`capture_waveform`/`capture_full_buffer` responses omit `cached`). The full-buffer cached response also includes the `onScreenWindow` index/time range; its `note` ends with “Cached snapshot from the app's memory; no device I/O was performed.”

- Cache lifecycle: one waveform snapshot and one full-buffer snapshot are kept. A new `capture_waveform` (or app live poll) replaces the waveform snapshot; a new `capture_full_buffer` (or app **Full buffer** / automatic depth capture) replaces the full-buffer snapshot; connect/disconnect clears both. `scope_status` reports `lastCapture` and `lastFullBuffer` IDs/timestamps so an agent can tell what is cached before calling.
- Errors: `McpException` with a message when the requested cache is empty ("No cached waveform capture is available…" / "No cached full-buffer capture is available…") or when `which` is not recognized.

Example: after `capture_full_buffer(maxPoints=100)`, this re-reads the same 20,000-point record at a different resolution without touching the scope:

```json
{ "which": "full_buffer", "maxPoints": 1000, "includeSamples": true }
```

### `render_last_capture` (read-only)

Renders the cached snapshot as a scope-style image with **no USB, shell, screenshot or other device I/O** and no state change. Both formats are generated in-process by `HantekDso.Core.Rendering.CaptureImageRenderer` (no external imaging libraries).

| Parameter | Default | Notes |
|---|---|---|
| `which` | `"waveform"` | `"waveform"`: the cached display-window snapshot (`LastCapture`), one panel with all channels present (approximate screen-fallback traces stay flagged in the metadata and title badge). `"full_buffer"`: the cached full record (`LastFullBuffer`) as two panels — the complete record with the on-screen window shaded and labelled, plus the on-screen-window detail below. |
| `format` | `"png"` | `"png"`: returns an MCP image content block (`image/png`) plus JSON metadata (same pattern as `get_screenshot`). `"svg"`: returns a single JSON text block whose `svg` field contains the standalone SVG markup (`mimeType: "image/svg+xml"`). |
| `save` | `true` | Also write the image under `%LOCALAPPDATA%\HantekDso50xx\captures\` as `waveform-{captureId}.png|svg` or `fullbuffer-{captureId}.png|svg` and include `savedPath`. Set `false` to skip disk output. |

Image geometry and content:

| Snapshot | Format | Size (px) | Content |
|---|---|---|---|
| `waveform` | `png` | 1200 × 620 | Title (`Hantek DSO5000 | cap-XXXX`), subtitle (`depth | timebase | points | span | sample interval`), per-channel legend (`CH1 100 mV/div`), scope-style graticule (one vertical line per timebase division), dashed trigger line at t=0, CH1 yellow / CH2 cyan traces (glow + crisp), ±4-div Y labels, 0-anchored time ticks, approximate badge (`APPROX - SCREEN`) when applicable, capture timestamp footer. |
| `waveform` | `svg` | 1200 × 600 | Same layout with vector text/badges (`APPROX · SCREEN` / `MERGED READS`) on a rounded dark panel. |
| `full_buffer` | `png` | 1200 × 830 | Two panels: `FULL RECORD` (all points, 0-anchored time ticks, on-screen window shaded/outlined and labelled `ON-SCREEN WINDOW`) and `ON-SCREEN WINDOW` (the window slice detail); legends, depth/timebase/record/window metadata and capture footer. |
| `full_buffer` | `svg` | 1200 × 870 | Same two-panel layout with vector text (`FULL RECORD`, `ON-SCREEN WINDOW`, record-index caption, etc.). |

Rendering decimates each trace to at most 1,600 drawn points for image clarity; the cached samples themselves are untouched. Y values use the same mapping as the app plot (`volts / Vdiv + POS/25` on a shared ±4-div grid, each channel scaled to its own V/div).

PNG response (image block + metadata):

```json
{
  "cached": true, "which": "full_buffer", "format": "png", "mimeType": "image/png",
  "width": 1200, "height": 830, "simulated": false,
  "captureId": "full-0002", "timestamp": "...", "origin": "ui",
  "memoryDepth": "4K", "recordPoints": 4000,
  "sampleIntervalSeconds": 4e-05, "recordDurationSeconds": 0.16,
  "windowStartIndex": 80, "windowPointCount": 3840,
  "timebase": { "index": 20, "label": "8 ms/div", "secondsPerDiv": 0.008, "screenDivisions": 16 },
  "channels": [ { "label": "CH1", "channel": 1, "voltsPerDiv": 0.1, "pointCount": 4000 } ],
  "savedPath": "C:\\Users\\...\\HantekDso50xx\\captures\\fullbuffer-full-0002.png",
  "note": "PNG rendered from the cached snapshot in the app's memory; no device I/O was performed."
}
```

SVG response (one JSON text block; `svg` omitted here for brevity):

```json
{
  "cached": true, "which": "waveform", "format": "svg", "mimeType": "image/svg+xml",
  "width": 1200, "height": 600, "captureId": "cap-0001", "approximate": false,
  "savedPath": "C:\\Users\\...\\HantekDso50xx\\captures\\waveform-cap-0001.svg",
  "note": "SVG markup rendered from the cached snapshot in the app's memory; no device I/O was performed.",
  "svg": "<svg xmlns=\"http://www.w3.org/2000/svg\" ...>...</svg>"
}
```

- Missing cache → MCP error (`No cached waveform capture is available…` / `No cached full-buffer capture is available…`); invalid `which`/`format` → argument error.
- Saving is best-effort: if the captures folder cannot be written, the image is still returned, `savedPath` is omitted and `saveError` explains why.
- Like `get_last_capture`, this reads only the two cached snapshots; call `capture_waveform` / `capture_full_buffer` first to refresh them.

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
- The client prevents unsafe writes: `set_channel` and `set_trigger` can only touch the verified-safe 0x11 fields; timebase/depth/averages/trigger-mode always go through keys. There is **no** MCP tool for arbitrary `WriteSettings`, arbitrary factory shell commands, calibration data, or firmware/debug commands. `capture_full_buffer` is the only tool that uses the factory shell on hardware, and only with the fixed read-only sequence described above (record-count validation, `/proc/<pid>/mem` copies to `/tmp`, `rm` of those two files).
- `set_channel`/`set_trigger` changes read the live block before writing and re-read after writing, so stale values are never written back. On a physical DSO5072P, `set_channel(offsetVolts=...)`, `set_trigger(levelVolts=...)`, `set_timebase`, `set_trigger(mode=...)` and `set_acquisition(mode/averages)` were exercised with all values restored afterwards.
- The simulator is honest but synthetic: `simulated: true` appears in status/capture/screenshot metadata. Use `--simulator` / `connect_scope("simulator")` for exploration and tests, not for claims about physical signals.
- `get_last_capture` and `render_last_capture` are purely in-memory and read-only: they neither touch the scope nor alter either cache. Remember that they return the *last* snapshots only — after a new capture (of that kind) or a reconnect, the previous data is gone. For fresh scope data, use `capture_waveform` / `capture_full_buffer`.
- Real hardware limitations (live `capture_waveform` returns only the on-screen window; `capture_full_buffer` requires firmware 3.40.0 and briefly stops acquisition; stopped-scope fallback is approximate; 40K is single-channel; stock firmware has no deep memory beyond 40K) are inherited from the protocol; see the README's hardware-status section.
