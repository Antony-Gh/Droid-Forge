using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DroidForge.Core.Enums;
using DroidForge.Core.Results;
using Microsoft.Win32.SafeHandles;

namespace DroidForge.Infrastructure.Samsung;

/// <summary>
/// Cross-platform <see cref="ILokeUsbChannelFactory"/> using native Windows SetupAPI + <c>winusb.dll</c>
/// when a Samsung Download Mode interface (<c>VID_04E8</c>) is bound to WinUSB, and returning explicit
/// unavailability diagnostics otherwise.
/// </summary>
public sealed class PlatformLokeUsbChannelFactory : ILokeUsbChannelFactory
{
    private static readonly Guid UsbDeviceInterfaceGuid = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");
    private static readonly Guid WinUsbDeviceInterfaceGuid = new("DEE824EF-729B-4A0E-9C14-B7117D33A817");

    public string? ProbeDownloadDeviceId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return WindowsWinUsbProbe.FindSamsungDownloadDevicePath(WinUsbDeviceInterfaceGuid)
            ?? WindowsWinUsbProbe.FindSamsungDownloadDevicePath(UsbDeviceInterfaceGuid);
    }

    public Task<Result<ILokeUsbChannel>> TryOpenChannelAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(Result<ILokeUsbChannel>.Failure(
                ErrorCode.ToolNotFound,
                "Direct Native Loke WinUSB transport currently requires Windows (use Heimdall CLI mode on Linux/macOS)."));
        }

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

        private sealed class WindowsWinUsbLokeChannel(
            string devicePath,
            SafeFileHandle fileHandle,
            IntPtr winUsbHandle,
            byte inPipe,
            byte outPipe) : ILokeUsbChannel
        {
            private int _disposed;
            public string DevicePath { get; } = devicePath;

            public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var arr = data.ToArray();
                if (!WinUsb_WritePipe(winUsbHandle, outPipe, arr, (uint)arr.Length, out var written, IntPtr.Zero) || written != arr.Length)
                {
                    throw new IOException($"WinUsb_WritePipe failed (Win32 {Marshal.GetLastWin32Error()}).");
                }

                return Task.CompletedTask;
            }

            public Task<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tmp = new byte[buffer.Length];
                if (!WinUsb_ReadPipe(winUsbHandle, inPipe, tmp, (uint)tmp.Length, out var read, IntPtr.Zero))
                {
                    throw new IOException($"WinUsb_ReadPipe failed (Win32 {Marshal.GetLastWin32Error()}).");
                }

                tmp.AsSpan(0, (int)read).CopyTo(buffer.Span);
                return Task.FromResult((int)read);
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    if (winUsbHandle != IntPtr.Zero) _ = WinUsb_Free(winUsbHandle);
                    fileHandle.Dispose();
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
        private static extern bool WinUsb_WritePipe(IntPtr interfaceHandle, byte pipeId, byte[] buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_ReadPipe(IntPtr interfaceHandle, byte pipeId, byte[] buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);
    }
}
