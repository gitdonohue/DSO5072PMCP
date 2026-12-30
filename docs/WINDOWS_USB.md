# Windows USB connection guide

## 1. Which port and cable?

Use the **USB-B device port on the rear** of the DSO5072P (the port that connects to a PC). Do **not** use the front USB-A host port intended for a flash drive. Use a data-capable USB cable, power the scope on, and let it finish booting before connecting.

The scope enumerates as:

| Item | Value |
|---|---|
| VID:PID | `049F:505A` (product string often `Gadget Serial v2.4`) |
| Interface | 0 |
| Bulk OUT | endpoint `0x02` |
| Bulk IN | endpoint `0x81` |
| Wire protocol | Hantek DSO5000P framed protocol (`'S'`, cmd, payload, checksum) — **not** USBTMC/SCPI |

The same interface is used by Hantek's Windows Scope application. **Only one program can open it at a time.** Close Hantek Scope, any Python `hantek-dso` client, the WinUI app, or the stdio CLI before using another.

> **Hardware validation (DSO5072P, Windows 11 build 26300):** the WinUSB transport, settings/waveform/screenshot parsing, safe writes, key-driven timebase/trigger-mode/acquire changes, single-shot stop plus screen fallback, and the WinUI/MCP flows were validated on a physical DSO5072P on 2026-12-30. Hantek's `dstusb` package installed and bound on that machine but its kernel driver failed to load under VBS/HVCI (`0xC000026C`, problem code 39), so the validated binding is **WinUSB**. Details and test notes are in the top-level `README.md`.

## 2. Choose one driver path

The app auto-detects both paths. Bind **one** of the following drivers to the scope:

### Option A — Hantek's official DSO5000P driver (if it loads on your system)

Hantek distributes the DSO5000P driver (`dstusb.sys`, Device Manager name **Measurement Device**) with Scope software or as a standalone driver download from the DSO5000P product page. The driver installs the `Oscilloscope` service and exposes the DOS device **`\\.\Ezusb-0`**.

- The app's `DstUsbTransport` opens `\\.\Ezusb-N` (N = 0..3, the first present is used by `auto`) with overlapped I/O.
- Bulk transfers:
  - **Write** = `DeviceIoControl` IOCTL `0x22200D`, 4-byte pipe index input buffer, write payload passed via the output-buffer pointer.
  - **Read** = IOCTL `0x222012`, 4-byte pipe index input, read payload returned in the output buffer.
  - Default pipe indexes are `0` (bulk OUT `0x02`) and `1` (bulk IN `0x81`), matching the endpoint order in the configuration descriptor and Hantek's filter-driver layout.
- This path keeps Hantek's Scope software working (when this app is closed).

Install steps:

1. Download the DSO5000P driver from Hantek's DSO5000P / DSO5072P download section (the 2021 driver for DSO5000P or the newer Win11 driver package both contain `dstusb` components; the exact INF/package layout varies).
2. With the scope powered and connected to the rear port, run the installer (or **Update driver → Browse** in Device Manager and point it at the extracted `dstusb.inf` folder if there is no installer). Accept the unsigned/legacy-driver prompt if Windows shows one.
3. Device Manager should show a **Measurement Device** node (class *Measurement Device*) with no warning icon.
4. In the app press the refresh button (↻) beside the device list and confirm **USB · Hantek driver (dstusb)** appears; or run:

   ```powershell
   dotnet run --project src\HantekDso.Cli -- devices
   dotnet run --project src\HantekDso.Cli -- probe --device auto
   ```

The driver files from the official package used for reference are `dstusb.inf`, `dstusbAMD64.Sys` and `dstusb.cat` (driver version 3.4.7.000). The app deliberately does **not** redistribute or install drivers.

**Known issue on hardened Windows 11 systems:** on the validation machine, `pnputil /add-driver dstusb.inf /install` staged and bound the package, but Windows reported `CM_PROB_DRIVER_FAILED_LOAD` (problem code 39) and Kernel-PnP status `0xC000026C` (`\Driver\Oscilloscope failed to load`) with VBS/HVCI (Memory Integrity) enabled. `\\.\Ezusb-0` never appeared. If you see the same, uninstall that package and use the WinUSB option below:

```powershell
# Elevated PowerShell; adjust oemNN.inf to the published name from `pnputil /enum-drivers`
pnputil /delete-driver oem72.inf /uninstall
pnputil /scan-devices
```

The `DstUsbTransport` code path in this repository has not yet been exercised against working hardware; treat it as untested until a system loads `dstusb` successfully.

### Option B — WinUSB (Zadig or the local WinUSB package)

Use this if you prefer Microsoft's inbox WinUSB driver, do not want to install Hantek's legacy driver, or hit the driver-load failure above. Replacing the driver means Hantek's original Scope software will no longer see the scope until you reinstall the Hantek driver.

#### B1. Zadig (GUI)

1. Download and run [Zadig](https://zadig.akeo.ie/) as administrator.
2. Enable **Options → List All Devices**.
3. Select the scope (`049F:505A`, often shown as `Gadget Serial v2.4` or a USB composite/device entry).
4. Choose target driver **WinUSB** and click **Replace Driver** (or Install Driver).
5. The app now detects the interface through SetupAPI/WinUSB and lists **USB · WinUSB device**.
6. To revert, open Device Manager, right-click the device → **Uninstall device** (optionally “Attempt to remove the driver”), then rescan and install the Hantek driver again.

#### B2. Local WinUSB package (command line, used for validation)

`tools/windows/winusb/Install-HantekWinUsb.ps1` automates the same binding without Zadig's GUI:

```powershell
# Elevated PowerShell, from the repository root
powershell -ExecutionPolicy Bypass -File tools\windows\winusb\Install-HantekWinUsb.ps1
```

What it does:

1. Copies `HantekDsoWinUsb.inf` + `.cdf` to a temp folder and builds a catalog with the Windows SDK `makecat.exe`.
2. Creates (or reuses) a self-signed code-signing certificate **`CN=HantekDSO Local WinUSB Package`** in `LocalMachine\My`, exports it, and trusts it on this PC in `LocalMachine\Root` and `LocalMachine\TrustedPublisher`. This trust is local to the machine; remove the certificate from those stores if you no longer want to trust packages signed by it.
3. Signs `HantekDsoWinUsb.cat` with `signtool.exe`.
4. Runs `pnputil /add-driver HantekDsoWinUsb.inf /install`, which binds the inbox `winusb.sys` driver to `USB\VID_049F&PID_505A`, and prints the resulting PnP state.

Requirements: administrator PowerShell, Windows SDK signing tools (`makecat.exe`, `signtool.exe` under `Windows Kits\10\bin`), and the Windows PowerShell `PKI` module. If the device still uses another driver afterwards, remove the old package (as shown above) or use Device Manager → **Update driver → Browse** to the generated package, then rescan. On the validation machine this produced `Status: OK`, class `USBDevice`, service `WINUSB`, and the app immediately listed `USB · WinUSB device`.

The app's `WinUsbTransport` uses native WinUSB APIs (`WinUsb_Initialize`, `WinUsb_QueryInterfaceSettings`, `WinUsb_QueryPipe`, overlapped `WinUsb_ReadPipe`/`WinUsb_WritePipe`, `WinUsb_ResetPipe`) — no libusb DLL or third-party USB package is required.

> Do not install WinUSB while the Hantek `Ezusb` device is actively held by another program. Close Hantek Scope and other scope clients first.

## 3. Choosing the device in the app

- **Auto-detect USB** — first tries any present `dstusb` device (`Ezusb-0..3`), then the first WinUSB interface matching `049F:505A`.
- **USB · Hantek driver (dstusb)** appears when an `Ezusb-N` device is present.
- **USB · WinUSB device** appears for each matching WinUSB interface path.
- **Simulator · DSO5072P** is always available and is preselected when no real USB scope is detected. It contains only synthetic signals and is clearly marked **SIMULATED** in the app; never present simulated readings as hardware measurements.

The console equivalent is:

```powershell
dotnet run --project src\HantekDso.Cli -- devices
dotnet run --project src\HantekDso.Cli -- probe --device auto
```

`probe` connects, reads settings, captures CH1/CH2, verifies a screenshot transfer and writes `%TEMP%\opencode\hantek-probe.png` (or the platform temp equivalent). With a scope that is not on the rear port/off, `probe` prints the connection error.

## 4. Troubleshooting

| Symptom | What to check |
|---|---|
| `No Hantek DSO5000-series scope was found on USB` | Scope powered and fully booted; cable in the **rear USB-B** port; data cable (not charge-only); try another port/cable; confirm `049F:505A` appears in Device Manager (View → Show hidden devices / Devices by connection). |
| Device shows a yellow warning icon in Device Manager | Install the Hantek `dstusb.inf` or bind WinUSB with Zadig. A generic “USB Serial Device” / CDC driver will not work with this protocol. |
| `Could not open \\.\Ezusb-0 ...` | The Hantek driver is not installed, the scope is unplugged, or another program holds the device. Close Hantek Scope, this app's other instance, and the stdio CLI, then retry. |
| `... could not be opened through WinUSB` | The interface matched `049F:505A`, but WinUSB is not its active driver. Bind WinUSB (Zadig or `tools\windows\winusb\Install-HantekWinUsb.ps1`), or (if the Hantek `dstusb` driver is loaded) close the program that already owns the device and use the `dstusb` path. |
| `pnputil /add-driver dstusb.inf /install` succeeds but Device Manager shows problem code 39 / `CM_PROB_DRIVER_FAILED_LOAD` | Windows could not load `dstusbAMD64.SYS` (observed under VBS/HVCI with status `0xC000026C`). Remove that package and bind WinUSB instead (Option B). |
| `The scope does not answer` after the device opened | The first frame after claiming the interface is often lost (the client pings up to 10 times automatically). If it still fails: check you are on the rear port, the scope is running, and no other program owns the interface. Check `%LOCALAPPDATA%\HantekDso50xx\app.log`. |
| Works briefly, then timeouts | Long settings writes restart the scope's acquisition threads (~300 ms); the client waits and re-syncs. If **every** request times out while Device Manager still shows the WinUSB device healthy, the scope firmware/USB gadget may have frozen (observed after a channel-enable `0x11` write with a side menu open). Windows PnP restart may not recover it: close the app, power-cycle the scope, wait for boot, then reconnect. The app now temporarily hides the side menu around channel on/off writes and reports "Scope stopped responding" after three failed live polls. |
| USB device opens but every transfer times out with the `dstusb` driver | A hardware/firmware revision may number the internal pipes differently. Set environment variables `HANTEK_DSO_PIPE_OUT` and `HANTEK_DSO_PIPE_IN` to the pipe indexes reported by the driver (0..15), restart the app, and retry. Record the values if you find a working combination. |
| Waveform plot shows `APPROX · SCREEN` | The scope refused waveform data (usually because it is stopped). This is expected; press **Run** or **Single** again, or use the approximate trace. |
| MCP card shows `Stopped · error` | The preferred loopback port could not be bound. The app automatically tries the next ports when using the default; stop the conflicting server or set `--mcp-port` / `HANTEK_DSO_MCP_PORT`. |

### Logs and temporary files

- App diagnostic log: `%LOCALAPPDATA%\HantekDso50xx\app.log` (launch arguments, MCP bind URL/errors, unhandled exceptions).
- Captures: `%LOCALAPPDATA%\HantekDso50xx\captures` (PNG screenshots and CSV exports, also when saved via MCP `get_screenshot`/app export).
- CLI diagnostics go to stderr; stdio MCP mode reserves stdout for JSON-RPC.

## 5. Timing and protocol safety reminders

- Requests must be sent as **one** bulk write; the scope's serial gadget treats a gap as end-of-request and merges/rejects back-to-back frames. The client enforces ≥80 ms between requests and ≥300 ms after a settings write.
- Command `0x11` settings writes are restricted to fields verified safe. Writing `HORIZ-TB` directly is ignored; writing `TRIG-MODE` directly is ignored; writing memory depth directly can freeze/reboot the scope, so the tools use front-panel keys for those.
- The factory/debug marker `'C'` is used only for full-buffer capture on real hardware: read-only shell commands (`pidof dso.exe`, tiny `dd if=/proc/<pid>/mem ...` reads/copies into `/tmp`, `rm -f` of those two exact temporary files) with a record-count check against the selected depth; no factory writes, calibration access or arbitrary commands. Shell replies must stay small (a few hundred bytes); bulk buffer transfer uses a `/tmp` file read over the normal verified `0x10` command. Bootloader/FPGA/register debug commands are never used.
- Deep memory readings (512K/1M/2M) are not enabled in stock firmware 3.40.0 and are deliberately refused by the write guard.
- **Hardware-observed behavior built into the client:** after a single-shot capture the DSO5072P reported `TRIG-STATE = 5` (the client treats both `0` and `5` as Stop). Side-menu soft keys (`FN-1…FN-6`) are ignored while the side panel is hidden, so key-driven setters ensure the target menu is visible before pressing soft keys and wait the full ~300 ms settle before reading back. A first key-down immediately after showing a menu, or reading back too early, can otherwise double-toggle a setting.
