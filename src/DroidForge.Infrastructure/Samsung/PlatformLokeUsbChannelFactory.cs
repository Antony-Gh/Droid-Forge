using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DroidForge.Core.Enums;
using DroidForge.Core.Results;
using Microsoft.Win32.SafeHandles;

namespace DroidForge.Infrastructure.Samsung;

/// <summary>
/// Endpoint and interface selection discovered inside an active libusb configuration descriptor.
/// </summary>
public readonly record struct LibUsbBulkInterfaceSelection(
    byte InterfaceNumber,
    byte InEndpoint,
    byte OutEndpoint);

/// <summary>
/// Discovered Samsung Download Mode device descriptor metadata from libusb-1.0.
/// </summary>
public readonly record struct LibUsbDiscoveredDevice(
    IntPtr DeviceHandlePtr,
    byte BusNumber,
    byte Address,
    ushort VendorId,
    ushort ProductId);

/// <summary>
/// Abstraction over <c>libusb-1.0</c> native C calls to enable cross-platform Odin/Loke USB
/// without compile-time native dependencies and with deterministic unit testing.
/// </summary>
public interface ILibUsbNativeApi
{
    bool IsLoaded { get; }
    string LoadedLibraryName { get; }
    int Init(out IntPtr context);
    void Exit(IntPtr context);
    IReadOnlyList<LibUsbDiscoveredDevice> EnumerateDevices(IntPtr context, out IntPtr rawDeviceListPtr);
    void FreeDeviceList(IntPtr rawDeviceListPtr);
    int Open(IntPtr devicePtr, out IntPtr deviceHandle);
    void Close(IntPtr deviceHandle);
    bool TryFindBulkInterface(IntPtr devicePtr, out LibUsbBulkInterfaceSelection selection);
    int SetAutoDetachKernelDriver(IntPtr deviceHandle, int enable);
    int KernelDriverActive(IntPtr deviceHandle, int interfaceNumber);
    int DetachKernelDriver(IntPtr deviceHandle, int interfaceNumber);
    int ClaimInterface(IntPtr deviceHandle, int interfaceNumber);
    int ReleaseInterface(IntPtr deviceHandle, int interfaceNumber);
    int BulkTransfer(IntPtr deviceHandle, byte endpoint, byte[] data, int length, out int transferred, uint timeoutMs);
    string FormatError(int errorCode);
}

/// <summary>
/// Cross-platform <see cref="ILokeUsbChannelFactory"/> using native Windows SetupAPI + <c>winusb.dll</c>
/// on Windows, and dynamic <c>libusb-1.0</c> on Linux and macOS when a Samsung Download Mode interface (<c>VID_04E8</c>) is present.
/// </summary>
public sealed class PlatformLokeUsbChannelFactory(
    Func<bool>? isWindowsOverride,
    Func<bool>? isLinuxOverride,
    Func<bool>? isMacOsOverride,
    ILibUsbNativeApi? libUsbApi) : ILokeUsbChannelFactory
{
    private static readonly Guid UsbDeviceInterfaceGuid = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");
    private static readonly Guid WinUsbDeviceInterfaceGuid = new("DEE824EF-729B-4A0E-9C14-B7117D33A817");

    private readonly Func<bool> _isWindows = isWindowsOverride ?? OperatingSystem.IsWindows;
    private readonly Func<bool> _isLinux = isLinuxOverride ?? OperatingSystem.IsLinux;
    private readonly Func<bool> _isMacOs = isMacOsOverride ?? OperatingSystem.IsMacOS;
    private readonly Lazy<ILibUsbNativeApi> _libUsbApi = new(() => libUsbApi ?? DynamicLibUsbNativeApi.CreateForCurrentOs());

    public PlatformLokeUsbChannelFactory()
        : this(null, null, null, null)
    {
    }

    public string? ProbeDownloadDeviceId()
    {
        if (_isWindows() && OperatingSystem.IsWindows())
        {
            return WindowsWinUsbProbe.FindSamsungDownloadDevicePath(WinUsbDeviceInterfaceGuid)
                ?? WindowsWinUsbProbe.FindSamsungDownloadDevicePath(UsbDeviceInterfaceGuid);
        }

        if (_isLinux() || _isMacOs())
        {
            return LibUsbLokeProbe.FindSamsungDownloadDeviceId(_libUsbApi.Value);
        }

        return null;
    }

    public Task<Result<ILokeUsbChannel>> TryOpenChannelAsync(CancellationToken cancellationToken = default)
    {
        if (_isWindows() && OperatingSystem.IsWindows())
        {
            var path = WindowsWinUsbProbe.FindSamsungDownloadDevicePath(WinUsbDeviceInterfaceGuid)
                ?? WindowsWinUsbProbe.FindSamsungDownloadDevicePath(UsbDeviceInterfaceGuid);
            if (string.IsNullOrWhiteSpace(path))
            {
                return Task.FromResult(Result<ILokeUsbChannel>.Failure(
                    ErrorCode.DeviceOffline,
                    "No WinUSB-bound Samsung Download Mode USB interface (VID_04E8) found. Use Zadig to bind WinUSB driver or switch to Heimdall."));
            }

            return Task.FromResult(WindowsWinUsbProbe.OpenChannel(path));
        }

        if (_isLinux() || _isMacOs())
        {
            return Task.FromResult(LibUsbLokeProbe.OpenChannel(_libUsbApi.Value, _isMacOs()));
        }

        return Task.FromResult(Result<ILokeUsbChannel>.Failure(
            ErrorCode.ToolNotFound,
            "Direct Native Loke USB transport is not supported on this OS platform."));
    }

    [SupportedOSPlatform("windows")]
    private static class WindowsWinUsbProbe
    {
        private const uint DigcfPresent = 0x00000002;
        private const uint DigcfDeviceInterface = 0x00000010;
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;
        private const uint FileAttributeNormal = 0x00000080;
        private const uint FileFlagOverlapped = 0x40000000;

        public static string? FindSamsungDownloadDevicePath(Guid interfaceGuid)
        {
            var g = interfaceGuid;
            var hDevInfo = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
            if (hDevInfo == new IntPtr(-1) || hDevInfo == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var ifaceData = new SpDeviceInterfaceData { CbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
                for (uint idx = 0; SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref g, idx, ref ifaceData); idx++)
                {
                    _ = SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifaceData, IntPtr.Zero, 0, out var reqSize, IntPtr.Zero);
                    if (reqSize <= 4 || reqSize > 4096)
                    {
                        continue;
                    }

                    var detailBuf = Marshal.AllocHGlobal((int)reqSize);
                    try
                    {
                        Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifaceData, detailBuf, reqSize, out _, IntPtr.Zero))
                        {
                            continue;
                        }

                        var path = Marshal.PtrToStringUni(detailBuf + 4);
                        if (!string.IsNullOrWhiteSpace(path) &&
                            path.Contains("vid_04e8", StringComparison.OrdinalIgnoreCase) &&
                            (path.Contains("pid_685d", StringComparison.OrdinalIgnoreCase) ||
                             path.Contains("pid_6601", StringComparison.OrdinalIgnoreCase) ||
                             path.Contains("pid_68c3", StringComparison.OrdinalIgnoreCase)))
                        {
                            return path;
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailBuf);
                    }
                }
            }
            catch
            {
                // Best-effort USB interface enumeration.
            }
            finally
            {
                _ = SetupDiDestroyDeviceInfoList(hDevInfo);
            }

            return null;
        }

        public static Result<ILokeUsbChannel> OpenChannel(string devicePath)
        {
            var handle = CreateFile(
                devicePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                FileAttributeNormal | FileFlagOverlapped,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                handle.Dispose();
                return Result<ILokeUsbChannel>.Failure(
                    ErrorCode.PermissionDenied,
                    "Unable to open Samsung Download Mode USB device handle. Confirm WinUSB is installed for VID_04E8 via Zadig.");
            }

            if (!WinUsb_Initialize(handle, out var winUsbHandle) || winUsbHandle == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                handle.Dispose();
                return Result<ILokeUsbChannel>.Failure(
                    ErrorCode.ToolStartFailed,
                    $"WinUsb_Initialize failed (Win32 error {err}). Ensure WinUSB driver is active on this interface.");
            }

            if (!TryFindBulkEndpoints(winUsbHandle, out var inPipe, out var outPipe))
            {
                _ = WinUsb_Free(winUsbHandle);
                handle.Dispose();
                return Result<ILokeUsbChannel>.Failure(
                    ErrorCode.MalformedOutput,
                    "Opened WinUSB interface but could not find Bulk IN/OUT endpoints.");
            }

            return Result<ILokeUsbChannel>.Success(new WindowsWinUsbLokeChannel(devicePath, handle, winUsbHandle, inPipe, outPipe));
        }

        private static bool TryFindBulkEndpoints(IntPtr winUsbHandle, out byte inPipe, out byte outPipe)
        {
            inPipe = 0;
            outPipe = 0;
            if (!WinUsb_QueryInterfaceSettings(winUsbHandle, 0, out var ifaceDesc))
            {
                return false;
            }

            for (byte i = 0; i < ifaceDesc.NumEndpoints; i++)
            {
                if (!WinUsb_QueryPipe(winUsbHandle, 0, i, out var pipeInfo))
                {
                    continue;
                }

                // PipeType 2 == UsbdPipeTypeBulk
                if (pipeInfo.PipeType == 2)
                {
                    if ((pipeInfo.PipeId & 0x80) != 0 && inPipe == 0) inPipe = pipeInfo.PipeId;
                    else if ((pipeInfo.PipeId & 0x80) == 0 && outPipe == 0) outPipe = pipeInfo.PipeId;
                }
            }

            return inPipe != 0 && outPipe != 0;
        }

        private sealed class WindowsWinUsbLokeChannel : ILokeUsbChannel
        {
            private const uint PipeTransferTimeoutPolicy = 0x03;
            private const int ErrorIoPending = 997;
            private const int DefaultPipeTimeoutMs = 30_000;

            private readonly string _devicePath;
            private readonly SafeFileHandle _fileHandle;
            private readonly IntPtr _winUsbHandle;
            private readonly byte _inPipe;
            private readonly byte _outPipe;
            private int _disposed;

            public WindowsWinUsbLokeChannel(
                string devicePath,
                SafeFileHandle fileHandle,
                IntPtr winUsbHandle,
                byte inPipe,
                byte outPipe)
            {
                _devicePath = devicePath;
                _fileHandle = fileHandle;
                _winUsbHandle = winUsbHandle;
                _inPipe = inPipe;
                _outPipe = outPipe;

                uint timeoutMs = DefaultPipeTimeoutMs;
                _ = WinUsb_SetPipePolicy(winUsbHandle, inPipe, PipeTransferTimeoutPolicy, sizeof(uint), ref timeoutMs);
                _ = WinUsb_SetPipePolicy(winUsbHandle, outPipe, PipeTransferTimeoutPolicy, sizeof(uint), ref timeoutMs);
            }

            public string DevicePath => _devicePath;

            public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(WindowsWinUsbLokeChannel));
                }

                var arr = data.ToArray();
                var transferred = ExecuteOverlappedPipeTransfer(
                    _winUsbHandle,
                    _outPipe,
                    arr,
                    isRead: false,
                    cancellationToken);

                if (transferred != arr.Length)
                {
                    throw new IOException($"WinUsb_WritePipe transferred {transferred}/{arr.Length} bytes.");
                }

                return Task.CompletedTask;
            }

            public Task<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(WindowsWinUsbLokeChannel));
                }

                var tmp = new byte[buffer.Length];
                var read = (int)ExecuteOverlappedPipeTransfer(
                    _winUsbHandle,
                    _inPipe,
                    tmp,
                    isRead: true,
                    cancellationToken);

                var clamped = Math.Clamp(read, 0, buffer.Length);
                tmp.AsSpan(0, clamped).CopyTo(buffer.Span);
                return Task.FromResult(clamped);
            }

            private static uint ExecuteOverlappedPipeTransfer(
                IntPtr winUsbHandle,
                byte pipeId,
                byte[] buffer,
                bool isRead,
                CancellationToken cancellationToken)
            {
                using var waitEvent = new ManualResetEvent(false);
                var waitHandleRef = waitEvent.SafeWaitHandle;
                var addedRef = false;
                var overlappedSize = Marshal.SizeOf<NativeOverlapped>();
                var overlappedPtr = Marshal.AllocHGlobal(overlappedSize);
                var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                try
                {
                    waitHandleRef.DangerousAddRef(ref addedRef);
                    Marshal.StructureToPtr(
                        new NativeOverlapped { EventHandle = waitHandleRef.DangerousGetHandle() },
                        overlappedPtr,
                        fDeleteOld: false);

                    uint transferred = 0;
                    var ptr = pinned.AddrOfPinnedObject();
                    var ok = isRead
                        ? WinUsb_ReadPipe(winUsbHandle, pipeId, ptr, (uint)buffer.Length, out transferred, overlappedPtr)
                        : WinUsb_WritePipe(winUsbHandle, pipeId, ptr, (uint)buffer.Length, out transferred, overlappedPtr);

                    if (ok)
                    {
                        return transferred;
                    }

                    var err = Marshal.GetLastWin32Error();
                    if (err != ErrorIoPending)
                    {
                        throw new IOException(
                            $"{(isRead ? "WinUsb_ReadPipe" : "WinUsb_WritePipe")} failed (Win32 {err}).");
                    }

                    var signaled = WaitHandle.WaitAny(
                        [waitEvent, cancellationToken.WaitHandle],
                        DefaultPipeTimeoutMs + 2_000);

                    if (signaled == 0)
                    {
                        if (!WinUsb_GetOverlappedResult(winUsbHandle, overlappedPtr, out transferred, bWait: false))
                        {
                            var resErr = Marshal.GetLastWin32Error();
                            throw new IOException(
                                $"{(isRead ? "WinUsb_ReadPipe" : "WinUsb_WritePipe")} overlapped completion failed (Win32 {resErr}).");
                        }

                        return transferred;
                    }

                    _ = WinUsb_AbortPipe(winUsbHandle, pipeId);
                    _ = WinUsb_GetOverlappedResult(winUsbHandle, overlappedPtr, out _, bWait: true);

                    if (signaled == 1)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    throw new TimeoutException(
                        $"{(isRead ? "WinUsb_ReadPipe" : "WinUsb_WritePipe")} timed out after {DefaultPipeTimeoutMs} ms.");
                }
                finally
                {
                    pinned.Free();
                    Marshal.FreeHGlobal(overlappedPtr);
                    if (addedRef)
                    {
                        waitHandleRef.DangerousRelease();
                    }
                }
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    if (_winUsbHandle != IntPtr.Zero)
                    {
                        _ = WinUsb_AbortPipe(_winUsbHandle, _inPipe);
                        _ = WinUsb_AbortPipe(_winUsbHandle, _outPipe);
                        _ = WinUsb_Free(_winUsbHandle);
                    }

                    _fileHandle.Dispose();
                }

                return ValueTask.CompletedTask;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SpDeviceInterfaceData
        {
            public uint CbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public UIntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UsbInterfaceDescriptor
        {
            public byte Length;
            public byte DescriptorType;
            public byte InterfaceNumber;
            public byte AlternateSetting;
            public byte NumEndpoints;
            public byte InterfaceClass;
            public byte InterfaceSubClass;
            public byte InterfaceProtocol;
            public byte Interface;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinUsbPipeInformation
        {
            public uint PipeType;
            public byte PipeId;
            public ushort MaximumPacketSize;
            public byte Interval;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_Initialize(SafeFileHandle deviceHandle, out IntPtr interfaceHandle);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_Free(IntPtr interfaceHandle);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_QueryInterfaceSettings(IntPtr interfaceHandle, byte alternateInterfaceNumber, out UsbInterfaceDescriptor usbAltInterfaceDescriptor);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_QueryPipe(IntPtr interfaceHandle, byte alternateInterfaceNumber, byte pipeIndex, out WinUsbPipeInformation pipeInformation);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_SetPipePolicy(IntPtr interfaceHandle, byte pipeId, uint policyType, uint valueLength, ref uint value);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_AbortPipe(IntPtr interfaceHandle, byte pipeId);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_WritePipe(IntPtr interfaceHandle, byte pipeId, IntPtr buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_ReadPipe(IntPtr interfaceHandle, byte pipeId, IntPtr buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_GetOverlappedResult(IntPtr interfaceHandle, IntPtr overlapped, out uint numberOfBytesTransferred, bool bWait);
    }

    private static class LibUsbLokeProbe
    {
        private const ushort SamsungVendorId = 0x04E8;
        private const int LibUsbErrorAccess = -3;
        private const int LibUsbErrorBusy = -6;
        private const uint DefaultTransferTimeoutMs = 30_000;

        private static bool IsSamsungDownloadProduct(ushort pid) => pid is 0x685D or 0x6601 or 0x68C3;

        public static string? FindSamsungDownloadDeviceId(ILibUsbNativeApi api)
        {
            if (!api.IsLoaded || api.Init(out var ctx) != 0)
            {
                return null;
            }

            try
            {
                var devices = api.EnumerateDevices(ctx, out var rawList);
                try
                {
                    foreach (var d in devices)
                    {
                        if (d.VendorId == SamsungVendorId && IsSamsungDownloadProduct(d.ProductId))
                        {
                            return $"libusb:bus={d.BusNumber:D3},addr={d.Address:D3},vid={d.VendorId:X4},pid={d.ProductId:X4}";
                        }
                    }

                    return null;
                }
                finally
                {
                    if (rawList != IntPtr.Zero)
                    {
                        api.FreeDeviceList(rawList);
                    }
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                api.Exit(ctx);
            }
        }

        public static Result<ILokeUsbChannel> OpenChannel(ILibUsbNativeApi api, bool isMacOs)
        {
            if (!api.IsLoaded)
            {
                return Result<ILokeUsbChannel>.Failure(
                    ErrorCode.ToolNotFound,
                    isMacOs
                        ? "libusb-1.0 native library could not be loaded on macOS. Install via Homebrew ('brew install libusb') or switch Odin transport to Heimdall."
                        : "libusb-1.0 native library (libusb-1.0.so.0) could not be loaded on Linux. Install package 'libusb-1.0-0' or switch Odin transport to Heimdall.");
            }

            var initRc = api.Init(out var ctx);
            if (initRc != 0 || ctx == IntPtr.Zero)
            {
                return Result<ILokeUsbChannel>.Failure(
                    ErrorCode.ToolStartFailed,
                    $"Failed to initialize libusb-1.0 ({api.FormatError(initRc)}).");
            }

            var keepContext = false;
            var rawList = IntPtr.Zero;
            try
            {
                var devices = api.EnumerateDevices(ctx, out rawList);
                var match = devices.FirstOrDefault(d => d.VendorId == SamsungVendorId && IsSamsungDownloadProduct(d.ProductId));
                if (match.DeviceHandlePtr == IntPtr.Zero)
                {
                    return Result<ILokeUsbChannel>.Failure(
                        ErrorCode.DeviceOffline,
                        isMacOs
                            ? "No Samsung Download Mode USB device (VID_04E8) found via libusb-1.0. Boot into Download Mode and allow USB accessory access."
                            : "No Samsung Download Mode USB device (VID_04E8) found via libusb-1.0. Boot into Download Mode and verify udev rule (idVendor==\"04e8\").");
                }

                if (!api.TryFindBulkInterface(match.DeviceHandlePtr, out var selection))
                {
                    return Result<ILokeUsbChannel>.Failure(
                        ErrorCode.MalformedOutput,
                        "Detected Samsung Download Mode USB device via libusb-1.0, but could not locate Bulk IN/OUT endpoints.");
                }

                var openRc = api.Open(match.DeviceHandlePtr, out var devHandle);
                if (openRc != 0 || devHandle == IntPtr.Zero)
                {
                    return Result<ILokeUsbChannel>.Failure(
                        openRc == LibUsbErrorAccess ? ErrorCode.PermissionDenied : ErrorCode.ToolStartFailed,
                        openRc == LibUsbErrorAccess
                            ? (isMacOs
                                ? "Permission denied opening Samsung USB device via libusb-1.0. Close Kies/Smart Switch or grant USB permission."
                                : "Permission denied opening Samsung USB device via libusb-1.0. Add udev rule: SUBSYSTEM==\"usb\", ATTR{idVendor}==\"04e8\", MODE=\"0666\".")
                            : $"libusb_open failed: {api.FormatError(openRc)}.");
                }

                _ = api.SetAutoDetachKernelDriver(devHandle, 1);
                if (api.KernelDriverActive(devHandle, selection.InterfaceNumber) == 1)
                {
                    _ = api.DetachKernelDriver(devHandle, selection.InterfaceNumber);
                }

                var claimRc = api.ClaimInterface(devHandle, selection.InterfaceNumber);
                if (claimRc != 0)
                {
                    api.Close(devHandle);
                    return Result<ILokeUsbChannel>.Failure(
                        claimRc is LibUsbErrorAccess or LibUsbErrorBusy ? ErrorCode.PermissionDenied : ErrorCode.ToolStartFailed,
                        claimRc == LibUsbErrorBusy
                            ? "Samsung USB interface is busy (another process or cdc_acm holds it). Unload conflicting drivers and retry."
                            : $"libusb_claim_interface({selection.InterfaceNumber}) failed: {api.FormatError(claimRc)}.");
                }

                var path = $"libusb:{api.LoadedLibraryName}:bus={match.BusNumber:D3},addr={match.Address:D3},vid={match.VendorId:X4},pid={match.ProductId:X4},if={selection.InterfaceNumber}";
                keepContext = true;
                return Result<ILokeUsbChannel>.Success(new LibUsbLokeChannel(
                    path,
                    api,
                    ctx,
                    devHandle,
                    selection.InterfaceNumber,
                    selection.InEndpoint,
                    selection.OutEndpoint,
                    DefaultTransferTimeoutMs));
            }
            finally
            {
                if (rawList != IntPtr.Zero)
                {
                    api.FreeDeviceList(rawList);
                }

                if (!keepContext)
                {
                    api.Exit(ctx);
                }
            }
        }
    }

    private sealed class LibUsbLokeChannel(
        string devicePath,
        ILibUsbNativeApi api,
        IntPtr context,
        IntPtr deviceHandle,
        byte interfaceNumber,
        byte inEndpoint,
        byte outEndpoint,
        uint timeoutMs) : ILokeUsbChannel
    {
        private int _disposed;
        public string DevicePath { get; } = devicePath;

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(LibUsbLokeChannel));
            }

            var buf = data.ToArray();
            var rc = api.BulkTransfer(deviceHandle, outEndpoint, buf, buf.Length, out var transferred, timeoutMs);
            if (rc != 0 || transferred != buf.Length)
            {
                throw new IOException($"libusb bulk OUT write failed (rc={rc} {api.FormatError(rc)}, transferred={transferred}/{buf.Length}).");
            }

            return Task.CompletedTask;
        }

        public Task<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(LibUsbLokeChannel));
            }

            var tmp = new byte[buffer.Length];
            var rc = api.BulkTransfer(deviceHandle, inEndpoint, tmp, tmp.Length, out var transferred, timeoutMs);
            if (rc != 0)
            {
                throw new IOException($"libusb bulk IN read failed (rc={rc} {api.FormatError(rc)}).");
            }

            var count = Math.Clamp(transferred, 0, buffer.Length);
            tmp.AsSpan(0, count).CopyTo(buffer.Span);
            return Task.FromResult(count);
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { _ = api.ReleaseInterface(deviceHandle, interfaceNumber); } catch { }
                try { api.Close(deviceHandle); } catch { }
                try { api.Exit(context); } catch { }
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class DynamicLibUsbNativeApi : ILibUsbNativeApi
    {
        private readonly IntPtr _libraryHandle;
        private readonly LibUsbInitDelegate? _init;
        private readonly LibUsbExitDelegate? _exit;
        private readonly LibUsbGetDeviceListDelegate? _getDeviceList;
        private readonly LibUsbFreeDeviceListDelegate? _freeDeviceList;
        private readonly LibUsbGetDeviceDescriptorDelegate? _getDeviceDescriptor;
        private readonly LibUsbGetBusNumberDelegate? _getBusNumber;
        private readonly LibUsbGetDeviceAddressDelegate? _getDeviceAddress;
        private readonly LibUsbOpenDelegate? _open;
        private readonly LibUsbCloseDelegate? _close;
        private readonly LibUsbGetActiveConfigDescriptorDelegate? _getActiveConfigDescriptor;
        private readonly LibUsbFreeConfigDescriptorDelegate? _freeConfigDescriptor;
        private readonly LibUsbSetAutoDetachKernelDriverDelegate? _setAutoDetach;
        private readonly LibUsbKernelDriverActiveDelegate? _kernelDriverActive;
        private readonly LibUsbDetachKernelDriverDelegate? _detachKernelDriver;
        private readonly LibUsbClaimInterfaceDelegate? _claimInterface;
        private readonly LibUsbReleaseInterfaceDelegate? _releaseInterface;
        private readonly LibUsbBulkTransferDelegate? _bulkTransfer;
        private readonly LibUsbStrErrorDelegate? _strError;

        private DynamicLibUsbNativeApi(IntPtr libraryHandle, string loadedName)
        {
            _libraryHandle = libraryHandle;
            LoadedLibraryName = loadedName;
            if (libraryHandle == IntPtr.Zero)
            {
                return;
            }

            _init = Bind<LibUsbInitDelegate>("libusb_init");
            _exit = Bind<LibUsbExitDelegate>("libusb_exit");
            _getDeviceList = Bind<LibUsbGetDeviceListDelegate>("libusb_get_device_list");
            _freeDeviceList = Bind<LibUsbFreeDeviceListDelegate>("libusb_free_device_list");
            _getDeviceDescriptor = Bind<LibUsbGetDeviceDescriptorDelegate>("libusb_get_device_descriptor");
            _getBusNumber = Bind<LibUsbGetBusNumberDelegate>("libusb_get_bus_number");
            _getDeviceAddress = Bind<LibUsbGetDeviceAddressDelegate>("libusb_get_device_address");
            _open = Bind<LibUsbOpenDelegate>("libusb_open");
            _close = Bind<LibUsbCloseDelegate>("libusb_close");
            _getActiveConfigDescriptor = Bind<LibUsbGetActiveConfigDescriptorDelegate>("libusb_get_active_config_descriptor");
            _freeConfigDescriptor = Bind<LibUsbFreeConfigDescriptorDelegate>("libusb_free_config_descriptor");
            _setAutoDetach = BindOptional<LibUsbSetAutoDetachKernelDriverDelegate>("libusb_set_auto_detach_kernel_driver");
            _kernelDriverActive = BindOptional<LibUsbKernelDriverActiveDelegate>("libusb_kernel_driver_active");
            _detachKernelDriver = BindOptional<LibUsbDetachKernelDriverDelegate>("libusb_detach_kernel_driver");
            _claimInterface = Bind<LibUsbClaimInterfaceDelegate>("libusb_claim_interface");
            _releaseInterface = Bind<LibUsbReleaseInterfaceDelegate>("libusb_release_interface");
            _bulkTransfer = Bind<LibUsbBulkTransferDelegate>("libusb_bulk_transfer");
            _strError = BindOptional<LibUsbStrErrorDelegate>("libusb_strerror");

            IsLoaded = _init is not null
                && _exit is not null
                && _getDeviceList is not null
                && _freeDeviceList is not null
                && _getDeviceDescriptor is not null
                && _getBusNumber is not null
                && _getDeviceAddress is not null
                && _open is not null
                && _close is not null
                && _getActiveConfigDescriptor is not null
                && _freeConfigDescriptor is not null
                && _claimInterface is not null
                && _releaseInterface is not null
                && _bulkTransfer is not null;
        }

        public bool IsLoaded { get; }
        public string LoadedLibraryName { get; }

        public static DynamicLibUsbNativeApi CreateForCurrentOs()
        {
            string[] candidates = OperatingSystem.IsMacOS()
                ? ["libusb-1.0.0.dylib", "libusb-1.0.dylib", "/opt/homebrew/lib/libusb-1.0.dylib", "/usr/local/lib/libusb-1.0.dylib"]
                : ["libusb-1.0.so.0", "libusb-1.0.so"];

            foreach (var name in candidates)
            {
                if (NativeLibrary.TryLoad(name, out var handle))
                {
                    return new DynamicLibUsbNativeApi(handle, name);
                }
            }

            return new DynamicLibUsbNativeApi(IntPtr.Zero, string.Empty);
        }

        public int Init(out IntPtr context)
        {
            context = IntPtr.Zero;
            return _init?.Invoke(out context) ?? -99;
        }

        public void Exit(IntPtr context)
        {
            if (context != IntPtr.Zero)
            {
                _exit?.Invoke(context);
            }
        }

        public IReadOnlyList<LibUsbDiscoveredDevice> EnumerateDevices(IntPtr context, out IntPtr rawDeviceListPtr)
        {
            rawDeviceListPtr = IntPtr.Zero;
            if (_getDeviceList is null || _getDeviceDescriptor is null || _getBusNumber is null || _getDeviceAddress is null)
            {
                return [];
            }

            var count = _getDeviceList(context, out rawDeviceListPtr);
            if (count <= 0 || rawDeviceListPtr == IntPtr.Zero)
            {
                return [];
            }

            var result = new List<LibUsbDiscoveredDevice>();
            for (nint i = 0; i < count; i++)
            {
                var devPtr = Marshal.ReadIntPtr(rawDeviceListPtr, checked((int)i * IntPtr.Size));
                if (devPtr == IntPtr.Zero)
                {
                    break;
                }

                if (_getDeviceDescriptor(devPtr, out var desc) == 0)
                {
                    result.Add(new LibUsbDiscoveredDevice(
                        devPtr,
                        _getBusNumber(devPtr),
                        _getDeviceAddress(devPtr),
                        desc.IdVendor,
                        desc.IdProduct));
                }
            }

            return result;
        }

        public void FreeDeviceList(IntPtr rawDeviceListPtr)
        {
            if (rawDeviceListPtr != IntPtr.Zero)
            {
                _freeDeviceList?.Invoke(rawDeviceListPtr, 1);
            }
        }

        public int Open(IntPtr devicePtr, out IntPtr deviceHandle)
        {
            deviceHandle = IntPtr.Zero;
            return _open?.Invoke(devicePtr, out deviceHandle) ?? -99;
        }

        public void Close(IntPtr deviceHandle)
        {
            if (deviceHandle != IntPtr.Zero)
            {
                _close?.Invoke(deviceHandle);
            }
        }

        public bool TryFindBulkInterface(IntPtr devicePtr, out LibUsbBulkInterfaceSelection selection)
        {
            selection = default;
            if (_getActiveConfigDescriptor is null || _freeConfigDescriptor is null)
            {
                return false;
            }

            if (_getActiveConfigDescriptor(devicePtr, out var cfgPtr) != 0 || cfgPtr == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var cfg = Marshal.PtrToStructure<LibUsbConfigDescriptor>(cfgPtr);
                var ifSize = Marshal.SizeOf<LibUsbInterface>();
                var altSize = Marshal.SizeOf<LibUsbInterfaceDescriptor>();
                var epSize = Marshal.SizeOf<LibUsbEndpointDescriptor>();

                for (var i = 0; i < cfg.NumInterfaces; i++)
                {
                    var iface = Marshal.PtrToStructure<LibUsbInterface>(cfg.InterfacePtr + (i * ifSize));
                    for (var a = 0; a < iface.NumAltsetting; a++)
                    {
                        var alt = Marshal.PtrToStructure<LibUsbInterfaceDescriptor>(iface.AltsettingPtr + (a * altSize));
                        byte inEp = 0;
                        byte outEp = 0;
                        for (var e = 0; e < alt.NumEndpoints; e++)
                        {
                            var ep = Marshal.PtrToStructure<LibUsbEndpointDescriptor>(alt.EndpointPtr + (e * epSize));
                            // Transfer type bits [1:0] == 2 -> Bulk
                            if ((ep.BmAttributes & 0x03) == 2)
                            {
                                if ((ep.BEndpointAddress & 0x80) != 0 && inEp == 0) inEp = ep.BEndpointAddress;
                                else if ((ep.BEndpointAddress & 0x80) == 0 && outEp == 0) outEp = ep.BEndpointAddress;
                            }
                        }

                        if (inEp != 0 && outEp != 0)
                        {
                            selection = new LibUsbBulkInterfaceSelection(alt.BInterfaceNumber, inEp, outEp);
                            return true;
                        }
                    }
                }

                return false;
            }
            finally
            {
                _freeConfigDescriptor(cfgPtr);
            }
        }

        public int SetAutoDetachKernelDriver(IntPtr deviceHandle, int enable) =>
            _setAutoDetach?.Invoke(deviceHandle, enable) ?? 0;

        public int KernelDriverActive(IntPtr deviceHandle, int interfaceNumber) =>
            _kernelDriverActive?.Invoke(deviceHandle, interfaceNumber) ?? 0;

        public int DetachKernelDriver(IntPtr deviceHandle, int interfaceNumber) =>
            _detachKernelDriver?.Invoke(deviceHandle, interfaceNumber) ?? 0;

        public int ClaimInterface(IntPtr deviceHandle, int interfaceNumber) =>
            _claimInterface?.Invoke(deviceHandle, interfaceNumber) ?? -99;

        public int ReleaseInterface(IntPtr deviceHandle, int interfaceNumber) =>
            _releaseInterface?.Invoke(deviceHandle, interfaceNumber) ?? -99;

        public int BulkTransfer(IntPtr deviceHandle, byte endpoint, byte[] data, int length, out int transferred, uint timeoutMs)
        {
            transferred = 0;
            if (_bulkTransfer is null)
            {
                return -99;
            }

            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                return _bulkTransfer(deviceHandle, endpoint, handle.AddrOfPinnedObject(), length, out transferred, timeoutMs);
            }
            finally
            {
                handle.Free();
            }
        }

        public string FormatError(int errorCode)
        {
            if (_strError is null)
            {
                return $"code {errorCode}";
            }

            var ptr = _strError(errorCode);
            return ptr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(ptr) ?? $"code {errorCode}") : $"code {errorCode}";
        }

        private TDelegate? Bind<TDelegate>(string exportName) where TDelegate : Delegate =>
            NativeLibrary.TryGetExport(_libraryHandle, exportName, out var ptr)
                ? Marshal.GetDelegateForFunctionPointer<TDelegate>(ptr)
                : null;

        private TDelegate? BindOptional<TDelegate>(string exportName) where TDelegate : Delegate =>
            NativeLibrary.TryGetExport(_libraryHandle, exportName, out var ptr)
                ? Marshal.GetDelegateForFunctionPointer<TDelegate>(ptr)
                : null;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbInitDelegate(out IntPtr ctx);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LibUsbExitDelegate(IntPtr ctx);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint LibUsbGetDeviceListDelegate(IntPtr ctx, out IntPtr list);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LibUsbFreeDeviceListDelegate(IntPtr list, int unrefDevices);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbGetDeviceDescriptorDelegate(IntPtr dev, out LibUsbDeviceDescriptor desc);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte LibUsbGetBusNumberDelegate(IntPtr dev);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte LibUsbGetDeviceAddressDelegate(IntPtr dev);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbOpenDelegate(IntPtr dev, out IntPtr devHandle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LibUsbCloseDelegate(IntPtr devHandle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbGetActiveConfigDescriptorDelegate(IntPtr dev, out IntPtr config);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LibUsbFreeConfigDescriptorDelegate(IntPtr config);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbSetAutoDetachKernelDriverDelegate(IntPtr devHandle, int enable);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbKernelDriverActiveDelegate(IntPtr devHandle, int interfaceNumber);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbDetachKernelDriverDelegate(IntPtr devHandle, int interfaceNumber);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbClaimInterfaceDelegate(IntPtr devHandle, int interfaceNumber);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbReleaseInterfaceDelegate(IntPtr devHandle, int interfaceNumber);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LibUsbBulkTransferDelegate(IntPtr devHandle, byte endpoint, IntPtr data, int length, out int transferred, uint timeout);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr LibUsbStrErrorDelegate(int errcode);

        [StructLayout(LayoutKind.Sequential)]
        private struct LibUsbDeviceDescriptor
        {
            public byte BLength;
            public byte BDescriptorType;
            public ushort BcdUsb;
            public byte BDeviceClass;
            public byte BDeviceSubClass;
            public byte BDeviceProtocol;
            public byte BMaxPacketSize0;
            public ushort IdVendor;
            public ushort IdProduct;
            public ushort BcdDevice;
            public byte IManufacturer;
            public byte IProduct;
            public byte ISerialNumber;
            public byte BNumConfigurations;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LibUsbConfigDescriptor
        {
            public byte BLength;
            public byte BDescriptorType;
            public ushort WTotalLength;
            public byte NumInterfaces;
            public byte BConfigurationValue;
            public byte IConfiguration;
            public byte BmAttributes;
            public byte MaxPower;
            public IntPtr InterfacePtr;
            public IntPtr ExtraPtr;
            public int ExtraLength;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LibUsbInterface
        {
            public IntPtr AltsettingPtr;
            public int NumAltsetting;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LibUsbInterfaceDescriptor
        {
            public byte BLength;
            public byte BDescriptorType;
            public byte BInterfaceNumber;
            public byte BAlternateSetting;
            public byte NumEndpoints;
            public byte BInterfaceClass;
            public byte BInterfaceSubClass;
            public byte BInterfaceProtocol;
            public byte IInterface;
            public IntPtr EndpointPtr;
            public IntPtr ExtraPtr;
            public int ExtraLength;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LibUsbEndpointDescriptor
        {
            public byte BLength;
            public byte BDescriptorType;
            public byte BEndpointAddress;
            public byte BmAttributes;
            public ushort WMaxPacketSize;
            public byte BInterval;
            public byte BRefresh;
            public byte BSynchAddress;
            public IntPtr ExtraPtr;
            public int ExtraLength;
        }
    }
}
