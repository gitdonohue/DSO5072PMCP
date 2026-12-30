# Privacy Policy for DSO5000 Scope Workbench

**Effective date:** December 30, 2026  
**Publisher:** Charles Donohue

## Overview

DSO5000 Scope Workbench is a Windows desktop application for Hantek DSO5000P-series oscilloscopes (DSO5072P / DSO5102P / DSO5202P) with a built-in DSO5072P simulator. It connects to a scope over USB or runs the simulator locally, and exposes its tools to AI assistants through a Model Context Protocol (MCP) server bound to `127.0.0.1` (loopback only).

DSO5000 Scope Workbench does **not** operate any remote servers and does **not** collect telemetry, analytics, advertising identifiers, crash reports, or personal information. The publisher receives no data from the app.

## Data processed on your device

- **Waveforms, measurements, screenshots and exports:** Captured waveforms, full-buffer records, screenshots and exported PNG, SVG and CSV files are processed locally. Saved captures and exports are written only to the local captures folder (by default, `%LOCALAPPDATA%\HantekDso50xx\captures`) or to the location you choose.
- **Settings and logs:** Instrument settings and diagnostic logs are stored locally under `%LOCALAPPDATA%\HantekDso50xx`. In the Microsoft Store (MSIX) version, this local app data may be kept in the app package's private local storage.
- **USB device access:** The app communicates only with a locally attached Hantek DSO5000P-series oscilloscope through its USB driver (Hantek `dstusb.sys` or WinUSB). No device data leaves your PC.
- **MCP requests:** Requests from an AI client you connect to `http://127.0.0.1:5057/mcp` are processed locally and returned only to that client. The server listens on loopback only and is not reachable from other devices on your network.

## Network access and third-party services

DSO5000 Scope Workbench itself does not contact the internet. If you connect an AI assistant or another MCP client, that client may send the tool results it receives to its own service under its privacy policy. You choose which clients to connect.

Hantek Scope software, the Hantek USB driver and other Hantek applications are separate products that you may install from Hantek; they are not included in this app and are governed by their own terms and privacy practices.

## Data retention and deletion

All app data stays on your device. You can delete captures from the app or from the captures folder, and remove settings and logs by deleting `%LOCALAPPDATA%\HantekDso50xx`. Uninstalling DSO5000 Scope Workbench does not automatically remove captured files or the local data folder.

## Children's privacy

DSO5000 Scope Workbench is an engineering and test-instrument tool and is not directed to children under the age of 13.

## Changes to this policy

If this policy changes, the updated version and effective date will be published at this URL.

## Contact

Questions about this policy can be raised at <https://github.com/gitdonohue/DSO5072PMCP/issues>.
