# Third-party notices

## Hantek DSO5000P protocol research and layout files

- Project: **kooscode/hantek-dso5000p-linux** — <https://github.com/kooscode/hantek-dso5000p-linux>
- License: MIT (Copyright (c) 2026 kooscode)
- Files derived from or copied from that project:
  - `src/HantekDso.Core/Resources/protocol.inf` — layout of the scope's 208-byte settings block, copied from `hantek_dso/protocol.inf` and read from a DSO5102P running firmware 3.40.0 (210225).
  - `src/HantekDso.Core/Resources/keyprotocol.inf` — key names/order, copied from `hantek_dso/keyprotocol.inf`.
  - The framing, command set, waveform stream layout, screenshot/file chunking, settings field semantics, timing/pacing rules, safe-write list and host-side measurement/screen-trace algorithms in this repository are C# re-implementations based on that project's `protocol/PROTOCOL.md`, `api/API.md` and Python source. The simulator, UI, transports, MCP integration and tests are original to this repository.

Their MIT license text:

```
MIT License

Copyright (c) 2026 kooscode

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Hantek USB driver IOCTL observations

The Hantek `dstusb.sys` driver transport was written using the publicly documented protocol note that the Windows Hantek driver uses IOCTLs `0x22200d` (bulk write) and `0x222012` (bulk read), plus inspection of the driver package published by Hantek/Qingdao Hantek Electronic Co., Ltd. This repository does not redistribute Hantek's driver binaries. "Hantek", "DSO5072P" and related marks belong to their respective owner; this is an independent, unofficial interface.

## NuGet packages (restored at build time, not vendored)

| Package | Version | Used by | License (per package metadata) |
|---|---|---|---|
| `Microsoft.WindowsAppSDK` | 2.7.0 | `HantekDso.App` | Microsoft Windows App SDK license (see package `license.txt`) |
| `ModelContextProtocol` / `ModelContextProtocol.Core` / `ModelContextProtocol.AspNetCore` | 2.5.0 | MCP library, app, CLI | Apache-2.0 |
| `Microsoft.Extensions.Hosting` | 10.0.16 | CLI host | MIT |
| `Microsoft.NET.Test.Sdk` | 18.0.1 | tests | MIT |
| `xunit` | 2.9.3 | tests | Apache-2.0 |
| `xunit.runner.visualstudio` | 3.1.5 | tests | Apache-2.0 |

Transitive dependencies of the packages above remain under their respective licenses. Refer to the NuGet package licenses and the `*.deps.json`/published output for the complete dependency list.

## References (no code copied)

- Hantek DSO5000P series product/manual pages: <https://www.hantek.com/products/detail/26>
- Zadig / libwdi: <https://zadig.akeo.ie/> — used as an optional end-user tool to bind WinUSB; not bundled.
- Infineon/Cypress EZ-USB general-purpose driver IOCTL documentation — background for understanding bulk IOCTL buffer passing.
