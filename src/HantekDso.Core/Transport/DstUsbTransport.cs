using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using HantekDso.Core.Protocol;

namespace HantekDso.Core.Transport;

/// <summary>
/// Transport for Hantek's official DSO5000P USB driver (dstusb.sys, "Measurement Device").
/// The driver exposes \\.\Ezusb-N; bulk transfers use IOCTL 0x22200D (write) and 0x222012 (read),
/// with a 4-byte pipe index in the input buffer and the payload in the output buffer.
/// </summary>
public sealed class DstUsbTransport : IScopeTransport
{
    public const int VendorId = 0x049F;
    public const int ProductId = 0x505A;

    private const uint IoctlBulkWrite = 0x22200D;
    private const uint IoctlBulkRead = 0x222012;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint ErrorIoPending = 997;
    private const uint ErrorOperationAborted = 995;
    private const uint ErrorNotFound = 1168;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x102;
    private const uint WaitFailed = 0xFFFFFFFF;

    private readonly int _deviceIndex;
    private readonly int _pipeOut;
    private readonly int _pipeIn;
    private IntPtr _handle = InvalidHandleValue;
    private IntPtr _event;
    private bool _disposed;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    public DstUsbTransport(int deviceIndex = 0, int pipeOut = -1, int pipeIn = -1)
    {
        _deviceIndex = deviceIndex;
        _pipeOut = pipeOut >= 0 ? pipeOut : ReadPipeOverride("HANTEK_DSO_PIPE_OUT", 0);
        _pipeIn = pipeIn >= 0 ? pipeIn : ReadPipeOverride("HANTEK_DSO_PIPE_IN", 1);
    }

    public string Name => "Hantek USB driver (dstusb.sys)";
    public string Description => $@"\\.\Ezusb-{_deviceIndex} · bulk pipes out {_pipeOut} / in {_pipeIn}";
    public bool IsSimulated => false;
    public int InterRequestGapMs => 80;
    public int SettingsWriteSettleMs => 300;
    public int KeyReadbackDelayMs => 100;

    public static bool IsDevicePresent(int deviceIndex = 0)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        IntPtr handle = CreateFileW($@"\\.\Ezusb-{deviceIndex}", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileAttributeNormal, IntPtr.Zero);
        if (handle == InvalidHandleValue)
        {
            return false;
        }

        CloseHandle(handle);
        return true;
    }

    public void Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsWindows())
        {
            throw new DsoConnectionException("The Hantek USB driver transport is only available on Windows.");
        }

        if (_handle != InvalidHandleValue)
        {
            return;
        }

        string path = $@"\\.\Ezusb-{_deviceIndex}";
        IntPtr handle = CreateFileW(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileAttributeNormal | FileFlagOverlapped, IntPtr.Zero);
        if (handle == InvalidHandleValue)
        {
            int error = Marshal.GetLastWin32Error();
            throw new DsoConnectionException(
                $"Could not open the Hantek USB device at {path} ({new Win32Exception(error).Message}). " +
                "Check that the DSO5000P driver is installed, the scope is on and connected to its rear USB-B port, and no other program is using it.");
        }

        IntPtr ioEvent = CreateEventW(IntPtr.Zero, false, false, null);
        if (ioEvent == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            CloseHandle(handle);
            throw new DsoConnectionException($"Could not create an I/O event for {path}: {new Win32Exception(error).Message}", new Win32Exception(error));
        }

        _handle = handle;
        _event = ioEvent;
    }

    public void Write(ReadOnlySpan<byte> data, int timeoutMs = 2000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureOpen();
        if (data.Length == 0)
        {
            return;
        }

        byte[] copy = data.ToArray();
        int written = PerformIo(IoctlBulkWrite, _pipeOut, copy, copy.Length, timeoutMs, throwOnTimeout: true);
        if (written != copy.Length)
        {
            throw new DsoTransportException($"Short USB write: {written} of {copy.Length} bytes.");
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

        int request = Math.Min(buffer.Length, 64 * 1024);
        byte[] temp = new byte[request];
        int read = PerformIo(IoctlBulkRead, _pipeIn, temp, request, Math.Max(1, timeoutMs), throwOnTimeout: false);
        if (read > 0)
        {
            temp.AsSpan(0, Math.Min(read, buffer.Length)).CopyTo(buffer);
        }

        return read;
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
        if (_handle != InvalidHandleValue)
        {
            CloseHandle(_handle);
            _handle = InvalidHandleValue;
        }

        if (_event != IntPtr.Zero)
        {
            CloseHandle(_event);
            _event = IntPtr.Zero;
        }
    }

    private int PerformIo(uint ioctl, int pipeIndex, byte[] buffer, int count, int timeoutMs, bool throwOnTimeout)
    {
        byte[] input = BitConverter.GetBytes(pipeIndex);
        GCHandle inputPin = default;
        GCHandle dataPin = default;
        try
        {
            inputPin = GCHandle.Alloc(input, GCHandleType.Pinned);
            dataPin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            ResetEvent(_event);
            NativeOverlapped overlapped = new() { EventHandle = _event };

            bool started = DeviceIoControl(
                _handle,
                ioctl,
                inputPin.AddrOfPinnedObject(),
                (uint)input.Length,
                dataPin.AddrOfPinnedObject(),
                (uint)count,
                out _,
                ref overlapped);

            int startError = 0;
            if (!started)
            {
                startError = Marshal.GetLastWin32Error();
                if (startError != ErrorIoPending)
                {
                    throw new DsoTransportException($"USB bulk transfer failed to start (Win32 {startError}: {new Win32Exception(startError).Message}).");
                }
            }

            uint wait = WaitForSingleObject(_event, (uint)Math.Max(1, timeoutMs));
            if (wait == WaitTimeout)
            {
                CancelIoEx(_handle, ref overlapped);
                GetOverlappedResult(_handle, ref overlapped, out _, true);
                if (throwOnTimeout)
                {
                    throw new DsoTimeoutException($"USB write timed out after {timeoutMs} ms.");
                }

                return 0;
            }

            if (wait != WaitObject0)
            {
                int waitError = wait == WaitFailed ? Marshal.GetLastWin32Error() : (int)wait;
                CancelIoEx(_handle, ref overlapped);
                GetOverlappedResult(_handle, ref overlapped, out _, true);
                throw new DsoTransportException($"Waiting for USB transfer completion failed (Win32 {waitError}: {new Win32Exception(waitError).Message}).");
            }

            if (!GetOverlappedResult(_handle, ref overlapped, out uint transferred, false))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorOperationAborted)
                {
                    if (throwOnTimeout)
                    {
                        throw new DsoTimeoutException("USB transfer was aborted.");
                    }

                    return 0;
                }

                throw new DsoTransportException($"USB bulk transfer failed (Win32 {error}: {new Win32Exception(error).Message}).");
            }

            return (int)transferred;
        }
        finally
        {
            if (dataPin.IsAllocated) dataPin.Free();
            if (inputPin.IsAllocated) inputPin.Free();
        }
    }

    private void EnsureOpen()
    {
        if (_handle == InvalidHandleValue)
        {
            throw new DsoConnectionException("The Hantek USB driver transport is not open.");
        }
    }

    private static int ReadPipeOverride(string variable, int fallback)
    {
        string? text = Environment.GetEnvironmentVariable(variable);
        return int.TryParse(text, out int value) && value is >= 0 and <= 15 ? value : fallback;
    }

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
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(IntPtr hFile, ref NativeOverlapped lpOverlapped, out uint lpNumberOfBytesTransferred, [MarshalAs(UnmanagedType.Bool)] bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(IntPtr hFile, ref NativeOverlapped lpOverlapped);
}
