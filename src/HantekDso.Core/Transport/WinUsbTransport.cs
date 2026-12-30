using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using HantekDso.Core.Protocol;

namespace HantekDso.Core.Transport;

/// <summary>
/// Native WinUSB transport for a DSO5000P bound to Microsoft's WinUSB driver (for example with
/// Zadig). It enumerates USB device interfaces for VID 049F / PID 505A, claims interface 0 and
/// uses the bulk OUT/IN pipes (normally 0x02/0x81).
/// </summary>
public sealed class WinUsbTransport : IScopeTransport
{
    private const int ErrorIoPending = 997;
    private const int ErrorOperationAborted = 995;
    private const int ErrorSemTimeout = 121;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorNotFound = 1168;
    private const uint ErrorSuccess = 0;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x102;
    private const uint WaitFailed = 0xFFFFFFFF;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint UsbdPipeTypeBulk = 2;

    private static readonly Guid UsbDeviceInterfaceGuid = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private readonly string _devicePath;
    private IntPtr _deviceHandle = InvalidHandleValue;
    private IntPtr _winUsbHandle;
    private IntPtr _ioEvent;
    private byte _pipeOut;
    private byte _pipeIn;
    private bool _disposed;

    public WinUsbTransport(string devicePath)
    {
        _devicePath = devicePath;
    }

    public string Name => "WinUSB";
    public string Description => "WinUSB interface · VID 049F PID 505A";
    public bool IsSimulated => false;
    public int InterRequestGapMs => 80;
    public int SettingsWriteSettleMs => 300;
    public int KeyReadbackDelayMs => 100;

    /// <summary>Returns device interface paths for connected 049F:505A USB devices.</summary>
    public static IReadOnlyList<string> FindDevicePaths()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        List<string> paths = [];
        Guid guid = UsbDeviceInterfaceGuid;
        IntPtr infoSet = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (infoSet == InvalidHandleValue)
        {
            return paths;
        }

        try
        {
            for (uint index = 0; ; index++)
            {
                SpDeviceInterfaceData data = new() { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(infoSet, IntPtr.Zero, ref guid, index, ref data))
                {
                    if (Marshal.GetLastWin32Error() == ErrorNoMoreItems)
                    {
                        break;
                    }

                    continue;
                }

                SetupDiGetDeviceInterfaceDetailW(infoSet, ref data, IntPtr.Zero, 0, out uint required, IntPtr.Zero);
                int error = Marshal.GetLastWin32Error();
                if (required == 0 || (error != ErrorInsufficientBuffer && error != 0))
                {
                    continue;
                }

                IntPtr detail = Marshal.AllocHGlobal((int)required);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(infoSet, ref data, detail, required, out _, IntPtr.Zero))
                    {
                        continue;
                    }

                    string path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4)) ?? string.Empty;
                    if (path.Contains("vid_049f&pid_505a", StringComparison.OrdinalIgnoreCase))
                    {
                        paths.Add(path);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(infoSet);
        }

        return paths;
    }

    public void Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsWindows())
        {
            throw new DsoConnectionException("WinUSB is only available on Windows.");
        }

        if (_deviceHandle != InvalidHandleValue)
        {
            return;
        }

        IntPtr device = CreateFileW(_devicePath, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileAttributeNormal | FileFlagOverlapped, IntPtr.Zero);
        if (device == InvalidHandleValue)
        {
            int error = Marshal.GetLastWin32Error();
            throw new DsoConnectionException($"Could not open USB device {ShortPath(_devicePath)} (Win32 {error}: {new Win32Exception(error).Message}).", new Win32Exception(error));
        }

        if (!WinUsb_Initialize(device, out IntPtr winUsb))
        {
            int error = Marshal.GetLastWin32Error();
            CloseHandle(device);
            throw new DsoConnectionException(
                $"The device {ShortPath(_devicePath)} could not be opened through WinUSB (Win32 {error}: {new Win32Exception(error).Message}). " +
                "It may not be bound to WinUSB yet (bind it with Zadig), or it may be owned by the Hantek dstusb driver and in use by another program " +
                "(close Hantek Scope, other scope clients, or a second instance of this app).",
                new Win32Exception(error));
        }

        try
        {
            if (!WinUsb_QueryInterfaceSettings(winUsb, 0, out UsbInterfaceDescriptor descriptor))
            {
                int error = Marshal.GetLastWin32Error();
                throw new DsoConnectionException($"WinUsb_QueryInterfaceSettings failed (Win32 {error}: {new Win32Exception(error).Message}).");
            }

            byte? bulkOut = null;
            byte? bulkIn = null;
            byte? fallbackOut = null;
            byte? fallbackIn = null;
            for (byte index = 0; index < descriptor.bNumEndpoints; index++)
            {
                if (!WinUsb_QueryPipe(winUsb, 0, index, out WinUsbPipeInformation pipe) || pipe.PipeType != UsbdPipeTypeBulk)
                {
                    continue;
                }

                bool isIn = (pipe.PipeId & 0x80) != 0;
                if (pipe.PipeId == 0x02)
                {
                    bulkOut = pipe.PipeId;
                }
                else if (pipe.PipeId == 0x81)
                {
                    bulkIn = pipe.PipeId;
                }
                else if (isIn)
                {
                    fallbackIn ??= pipe.PipeId;
                }
                else
                {
                    fallbackOut ??= pipe.PipeId;
                }
            }

            bulkOut ??= fallbackOut;
            bulkIn ??= fallbackIn;
            if (bulkOut is null || bulkIn is null)
            {
                throw new DsoConnectionException("The WinUSB device does not expose the expected bulk OUT/IN pipe pair (0x02/0x81).");
            }

            IntPtr ioEvent = CreateEventW(IntPtr.Zero, false, false, null);
            if (ioEvent == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                throw new DsoConnectionException($"Could not create a WinUSB I/O event (Win32 {error}: {new Win32Exception(error).Message}).");
            }

            _deviceHandle = device;
            _winUsbHandle = winUsb;
            _ioEvent = ioEvent;
            _pipeOut = bulkOut.Value;
            _pipeIn = bulkIn.Value;
        }
        catch
        {
            WinUsb_Free(winUsb);
            CloseHandle(device);
            throw;
        }
    }

    public void Write(ReadOnlySpan<byte> data, int timeoutMs = 2000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureOpen();
        if (data.Length == 0)
        {
            return;
        }

        byte[] buffer = data.ToArray();
        GCHandle pin = default;
        try
        {
            pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            NativeOverlapped overlapped = new() { EventHandle = _ioEvent };
            ResetEvent(_ioEvent);
            bool started = WinUsb_WritePipe(_winUsbHandle, _pipeOut, pin.AddrOfPinnedObject(), (uint)buffer.Length, out _, ref overlapped);
            int startError = 0;
            if (!started)
            {
                startError = Marshal.GetLastWin32Error();
                if (startError != ErrorIoPending)
                {
                    throw new DsoTransportException($"WinUSB bulk write failed to start (Win32 {startError}: {new Win32Exception(startError).Message}).");
                }
            }

            uint wait = WaitForSingleObject(_ioEvent, (uint)Math.Max(1, timeoutMs));
            if (wait == WaitTimeout)
            {
                CancelIoEx(_deviceHandle, ref overlapped);
                WinUsb_GetOverlappedResult(_winUsbHandle, ref overlapped, out _, true);
                WinUsb_ResetPipe(_winUsbHandle, _pipeOut);
                throw new DsoTimeoutException($"WinUSB write timed out after {timeoutMs} ms.");
            }

            if (wait != WaitObject0)
            {
                int waitError = wait == WaitFailed ? Marshal.GetLastWin32Error() : (int)wait;
                CancelIoEx(_deviceHandle, ref overlapped);
                WinUsb_GetOverlappedResult(_winUsbHandle, ref overlapped, out _, true);
                throw new DsoTransportException($"Waiting for WinUSB write completion failed (Win32 {waitError}: {new Win32Exception(waitError).Message}).");
            }

            if (!WinUsb_GetOverlappedResult(_winUsbHandle, ref overlapped, out uint transferred, false))
            {
                int error = Marshal.GetLastWin32Error();
                throw new DsoTransportException($"WinUSB bulk write failed (Win32 {error}: {new Win32Exception(error).Message}).");
            }

            if (transferred != buffer.Length)
            {
                throw new DsoTransportException($"Short WinUSB write: {transferred} of {buffer.Length} bytes.");
            }
        }
        finally
        {
            if (pin.IsAllocated) pin.Free();
        }
    }

    public int Read(Span<byte> buffer, int timeoutMs = 500)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureOpen();
        if (buffer.Length == 0)
        {
            return 0;
        }

        int length = Math.Min(buffer.Length, 64 * 1024);
        byte[] temp = new byte[length];
        GCHandle pin = default;
        try
        {
            pin = GCHandle.Alloc(temp, GCHandleType.Pinned);
            NativeOverlapped overlapped = new() { EventHandle = _ioEvent };
            ResetEvent(_ioEvent);
            bool started = WinUsb_ReadPipe(_winUsbHandle, _pipeIn, pin.AddrOfPinnedObject(), (uint)length, out _, ref overlapped);
            int startError = 0;
            if (!started)
            {
                startError = Marshal.GetLastWin32Error();
                if (startError != ErrorIoPending)
                {
                    if (startError == ErrorSemTimeout)
                    {
                        WinUsb_ResetPipe(_winUsbHandle, _pipeIn);
                        return 0;
                    }

                    throw new DsoTransportException($"WinUSB bulk read failed to start (Win32 {startError}: {new Win32Exception(startError).Message}).");
                }
            }

            uint wait = WaitForSingleObject(_ioEvent, (uint)Math.Max(1, timeoutMs));
            if (wait == WaitTimeout)
            {
                CancelIoEx(_deviceHandle, ref overlapped);
                WinUsb_GetOverlappedResult(_winUsbHandle, ref overlapped, out _, true);
                WinUsb_ResetPipe(_winUsbHandle, _pipeIn);
                return 0;
            }

            if (wait != WaitObject0)
            {
                int waitError = wait == WaitFailed ? Marshal.GetLastWin32Error() : (int)wait;
                CancelIoEx(_deviceHandle, ref overlapped);
                WinUsb_GetOverlappedResult(_winUsbHandle, ref overlapped, out _, true);
                throw new DsoTransportException($"Waiting for WinUSB read completion failed (Win32 {waitError}: {new Win32Exception(waitError).Message}).");
            }

            if (!WinUsb_GetOverlappedResult(_winUsbHandle, ref overlapped, out uint transferred, false))
            {
                int error = Marshal.GetLastWin32Error();
                if (error is ErrorOperationAborted or ErrorSemTimeout)
                {
                    WinUsb_ResetPipe(_winUsbHandle, _pipeIn);
                    return 0;
                }

                throw new DsoTransportException($"WinUSB bulk read failed (Win32 {error}: {new Win32Exception(error).Message}).");
            }

            int count = (int)Math.Min(transferred, (uint)buffer.Length);
            temp.AsSpan(0, count).CopyTo(buffer);
            return count;
        }
        finally
        {
            if (pin.IsAllocated) pin.Free();
        }
    }

    public int Drain(int quietMs = 50)
    {
        int total = 0;
        byte[] temp = new byte[4096];
        while (total < 4 * 1024 * 1024)
        {
            int read = Read(temp, Math.Max(1, quietMs));
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_winUsbHandle != IntPtr.Zero)
        {
            WinUsb_Free(_winUsbHandle);
            _winUsbHandle = IntPtr.Zero;
        }

        if (_deviceHandle != InvalidHandleValue)
        {
            CloseHandle(_deviceHandle);
            _deviceHandle = InvalidHandleValue;
        }

        if (_ioEvent != IntPtr.Zero)
        {
            CloseHandle(_ioEvent);
            _ioEvent = IntPtr.Zero;
        }
    }

    private void EnsureOpen()
    {
        if (_deviceHandle == InvalidHandleValue || _winUsbHandle == IntPtr.Zero)
        {
            throw new DsoConnectionException("The WinUSB transport is not open.");
        }
    }

    internal static string ShortPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "USB device";
        }

        int hash = path.LastIndexOf('#');
        if (hash > 0)
        {
            int previous = path.LastIndexOf('#', hash - 1);
            if (previous >= 0 && hash - previous > 1)
            {
                return path.Substring(previous + 1, hash - previous - 1);
            }
        }

        return path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UsbInterfaceDescriptor
    {
        public byte bLength;
        public byte bDescriptorType;
        public byte bInterfaceNumber;
        public byte bAlternateSetting;
        public byte bNumEndpoints;
        public byte bInterfaceClass;
        public byte bInterfaceSubClass;
        public byte bInterfaceProtocol;
        public byte iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinUsbPipeInformation
    {
        public int PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint detailSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr lpEventAttributes, [MarshalAs(UnmanagedType.Bool)] bool bManualReset, [MarshalAs(UnmanagedType.Bool)] bool bInitialState, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ResetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(IntPtr hFile, ref NativeOverlapped lpOverlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_Initialize(IntPtr deviceHandle, out IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_Free(IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_QueryInterfaceSettings(IntPtr interfaceHandle, byte alternateInterfaceNumber, out UsbInterfaceDescriptor descriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_QueryPipe(IntPtr interfaceHandle, byte alternateInterfaceNumber, byte pipeIndex, out WinUsbPipeInformation pipeInformation);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_ReadPipe(IntPtr interfaceHandle, byte pipeId, IntPtr buffer, uint bufferLength, out uint lengthTransferred, ref NativeOverlapped overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_WritePipe(IntPtr interfaceHandle, byte pipeId, IntPtr buffer, uint bufferLength, out uint lengthTransferred, ref NativeOverlapped overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_GetOverlappedResult(IntPtr interfaceHandle, ref NativeOverlapped overlapped, out uint lengthTransferred, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_ResetPipe(IntPtr interfaceHandle, byte pipeId);
}
