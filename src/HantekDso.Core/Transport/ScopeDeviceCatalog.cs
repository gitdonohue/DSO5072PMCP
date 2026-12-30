using HantekDso.Core.Models;
using HantekDso.Core.Protocol;

namespace HantekDso.Core.Transport;

/// <summary>Discovers real USB transports plus the built-in simulator.</summary>
public static class ScopeDeviceCatalog
{
    public const string SimulatorId = "simulator";
    public const string AutoId = "auto";

    public static IReadOnlyList<ScopeDeviceInfo> Discover()
    {
        List<ScopeDeviceInfo> devices = [];
        if (OperatingSystem.IsWindows())
        {
            for (int index = 0; index < 4; index++)
            {
                try
                {
                    if (DstUsbTransport.IsDevicePresent(index))
                    {
                        devices.Add(new ScopeDeviceInfo(
                            $"dstusb:{index}",
                            "Hantek DSO5000 series (Hantek USB driver)",
                            "Hantek dstusb.sys",
                            $@"\\.\Ezusb-{index} · VID 049F PID 505A",
                            IsSimulated: false));
                    }
                }
                catch
                {
                    // Device probing must never break discovery.
                }
            }

            try
            {
                foreach (string path in WinUsbTransport.FindDevicePaths())
                {
                    devices.Add(new ScopeDeviceInfo(
                        $"winusb:{path}",
                        "Hantek DSO5000 series (WinUSB)",
                        "WinUSB",
                        WinUsbTransport.ShortPath(path),
                        IsSimulated: false));
                }
            }
            catch
            {
                // SetupAPI enumeration is best-effort.
            }
        }

        devices.Add(new ScopeDeviceInfo(
            SimulatorId,
            "Simulator — DSO5072P",
            "Built-in simulator",
            "Synthetic CH1 1 kHz sine, CH2 1 kHz square; no hardware required",
            IsSimulated: true));

        return devices;
    }

    public static IScopeTransport Create(string? deviceId)
    {
        string id = string.IsNullOrWhiteSpace(deviceId) ? AutoId : deviceId.Trim();
        if (string.Equals(id, SimulatorId, StringComparison.OrdinalIgnoreCase) || string.Equals(id, "sim", StringComparison.OrdinalIgnoreCase))
        {
            return new SimulatorTransport();
        }

        if (id.StartsWith("dstusb:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(id.AsSpan("dstusb:".Length), out int dstIndex) &&
            dstIndex is >= 0 and < 4)
        {
            return new DstUsbTransport(dstIndex);
        }

        if (id.StartsWith("winusb:", StringComparison.OrdinalIgnoreCase))
        {
            string path = id["winusb:".Length..];
            if (path.Length == 0)
            {
                throw new DsoConnectionException("WinUSB device id is missing its interface path.");
            }

            return new WinUsbTransport(path);
        }

        if (id.Equals(AutoId, StringComparison.OrdinalIgnoreCase) || id.Equals("usb", StringComparison.OrdinalIgnoreCase))
        {
            if (OperatingSystem.IsWindows())
            {
                for (int index = 0; index < 4; index++)
                {
                    if (DstUsbTransport.IsDevicePresent(index))
                    {
                        return new DstUsbTransport(index);
                    }
                }

                IReadOnlyList<string> paths = WinUsbTransport.FindDevicePaths();
                if (paths.Count > 0)
                {
                    return new WinUsbTransport(paths[0]);
                }
            }

            throw new DsoConnectionException(
                "No Hantek DSO5000-series scope was found on USB (expected VID 049F, PID 505A on the rear USB-B device port). " +
                "Power the scope on, check the cable, and install the Hantek DSO5000P USB driver or bind WinUSB with Zadig. " +
                "To explore without hardware, connect with deviceId 'simulator'.");
        }

        throw new DsoConnectionException($"Unknown device id '{id}'. Use 'auto', 'simulator' or an id returned by list_devices.");
    }

    public static ScopeDeviceInfo Describe(IScopeTransport transport) => new(
        transport.IsSimulated ? SimulatorId : "usb",
        transport.IsSimulated ? "Simulator — DSO5072P" : "Hantek DSO5000 series",
        transport.Name,
        transport.Description,
        transport.IsSimulated);
}
