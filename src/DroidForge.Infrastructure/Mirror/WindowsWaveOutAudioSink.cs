using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Windows PCM audio output sink backed by built-in <c>winmm.dll</c> (<c>waveOut*</c>)
/// with a bounded unmanaged ring buffer and drop-on-overflow backpressure protection.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsWaveOutAudioSink(ILogger<WindowsWaveOutAudioSink> logger) : IMirrorAudioSink
{
    private const uint WaveMapper = unchecked((uint)-1);
    private const uint CallbackNull = 0;
    private const ushort WaveFormatPcm = 1;
    private const int WhdrDone = 0x00000001;
    private const int WhdrPrepared = 0x00000002;
    private const int BufferCount = 8;
    private const int BufferCapacityBytes = 16_384;

    private static readonly int WaveHdrSize = Marshal.SizeOf<WaveHdr>();
    private static readonly int DwFlagsOffset = (int)Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.dwFlags));

    private readonly ILogger<WindowsWaveOutAudioSink> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly Lock _sync = new();

    private nint _hWaveOut;
    private BufferSlot[] _slots = [];
    private int _blockAlign;
    private volatile bool _active;
    private int _disposed;

    public bool IsAudioOutputActive => _active;

    public string MechanismDescription => _active
        ? "Windows WaveOut (winmm.dll)"
        : "Windows WaveOut (inactive)";

    public Task<Result> StartAsync(
        int sampleRateHz,
        int channels,
        int bitsPerSample,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Windows audio sink has been disposed."));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Windows audio sink start cancelled."));
        }

        var formatCheck = MirrorAudioSinkValidation.ValidateFormat(sampleRateHz, channels, bitsPerSample);
        if (!formatCheck.IsSuccess)
        {
            return Task.FromResult(formatCheck);
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Windows audio sink has been disposed."));
            }

            if (_active || _hWaveOut != 0)
            {
                return Task.FromResult(Result.Failure(ErrorCode.OperationConflict, "Windows audio sink is already active."));
            }

            uint deviceCount;
            try
            {
                deviceCount = waveOutGetNumDevs();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolNotFound, "Windows multimedia library (winmm.dll) is unavailable.", ex.Message));
            }

            if (deviceCount == 0)
            {
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolNotFound, "No Windows audio output device is present."));
            }

            var blockAlign = (ushort)(channels * (bitsPerSample / 8));
            var format = new WaveFormatEx
            {
                wFormatTag = WaveFormatPcm,
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)sampleRateHz,
                nAvgBytesPerSec = (uint)(sampleRateHz * blockAlign),
                nBlockAlign = blockAlign,
                wBitsPerSample = (ushort)bitsPerSample,
                cbSize = 0,
            };

            nint hWaveOut;
            uint openResult;
            try
            {
                openResult = waveOutOpen(out hWaveOut, WaveMapper, ref format, 0, 0, CallbackNull);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolNotFound, "Windows multimedia library (winmm.dll) is unavailable.", ex.Message));
            }

            if (openResult != 0 || hWaveOut == 0)
            {
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolStartFailed, $"Win32 waveOutOpen failed ({openResult})."));
            }

            BufferSlot[]? allocated = null;
            try
            {
                allocated = AllocateSlots(BufferCount, BufferCapacityBytes);
            }
            catch (Exception ex)
            {
                FreeSlots(allocated);
                TryCloseWaveOut(hWaveOut);
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolStartFailed, $"Could not allocate Windows waveOut ring buffers: {ex.Message}"));
            }

            _hWaveOut = hWaveOut;
            _slots = allocated;
            _blockAlign = blockAlign;
            _active = true;
            _logger.LogDebug(
                "Windows WaveOut audio sink started ({SampleRate} Hz, {Channels} ch, {BitsPerSample}-bit, {SlotCount}x{SlotBytes}B ring).",
                sampleRateHz,
                channels,
                bitsPerSample,
                BufferCount,
                BufferCapacityBytes);

            return Task.FromResult(Result.Success());
        }
    }

    public ValueTask<Result> WritePcmAsync(
        ReadOnlyMemory<byte> pcmBytes,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return ValueTask.FromResult(Result.Failure(ErrorCode.Cancelled, "Windows audio sink has been disposed."));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(Result.Failure(ErrorCode.Cancelled, "Windows audio write cancelled."));
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_active || _hWaveOut == 0 || _slots.Length == 0 || _blockAlign <= 0)
            {
                return ValueTask.FromResult(Result.Failure(ErrorCode.Cancelled, "Windows audio sink is not active."));
            }

            if (pcmBytes.IsEmpty)
            {
                return ValueTask.FromResult(Result.Success());
            }

            var chunkCheck = MirrorAudioSinkValidation.ValidatePcmChunk(pcmBytes, _blockAlign);
            if (!chunkCheck.IsSuccess)
            {
                return ValueTask.FromResult(chunkCheck);
            }

            try
            {
                ReclaimCompletedSlots();

                var maxSlotPayload = (_slots[0].DataCapacity / _blockAlign) * _blockAlign;
                if (maxSlotPayload <= 0)
                {
                    return ValueTask.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Audio frame alignment exceeds ring buffer slot capacity."));
                }

                var offset = 0;
                while (offset < pcmBytes.Length)
                {
                    var slot = FindFreeSlot();
                    if (slot is null)
                    {
                        _logger.LogDebug(
                            "Windows waveOut ring buffer saturated ({BufferCount} slots busy); dropping {RemainingBytes} stale PCM bytes.",
                            _slots.Length,
                            pcmBytes.Length - offset);
                        return ValueTask.FromResult(Result.Success());
                    }

                    var chunkLength = Math.Min(maxSlotPayload, pcmBytes.Length - offset);
                    var slice = pcmBytes.Slice(offset, chunkLength);
                    CopyToUnmanaged(slice, slot.DataPtr);

                    var header = new WaveHdr
                    {
                        lpData = slot.DataPtr,
                        dwBufferLength = (uint)chunkLength,
                        dwBytesRecorded = 0,
                        dwUser = 0,
                        dwFlags = 0,
                        dwLoops = 0,
                        lpNext = 0,
                        reserved = 0,
                    };
                    Marshal.StructureToPtr(header, slot.HeaderPtr, fDeleteOld: false);

                    var prepResult = waveOutPrepareHeader(_hWaveOut, slot.HeaderPtr, (uint)WaveHdrSize);
                    if (prepResult != 0)
                    {
                        return ValueTask.FromResult(
                            Result.Failure(ErrorCode.CommandFailed, $"Win32 waveOutPrepareHeader failed ({prepResult})."));
                    }

                    var writeResult = waveOutWrite(_hWaveOut, slot.HeaderPtr, (uint)WaveHdrSize);
                    if (writeResult != 0)
                    {
                        _ = waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, (uint)WaveHdrSize);
                        return ValueTask.FromResult(
                            Result.Failure(ErrorCode.CommandFailed, $"Win32 waveOutWrite failed ({writeResult})."));
                    }

                    slot.IsSubmitted = true;
                    offset += chunkLength;
                }

                return ValueTask.FromResult(Result.Success());
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return ValueTask.FromResult(
                    Result.Failure(ErrorCode.ToolNotFound, "Windows multimedia library (winmm.dll) is unavailable.", ex.Message));
            }
        }
    }

    public Task StopAsync()
    {
        lock (_sync)
        {
            StopLocked();
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            lock (_sync)
            {
                StopLocked();
            }
        }

        return ValueTask.CompletedTask;
    }

    private void ReclaimCompletedSlots()
    {
        foreach (var slot in _slots)
        {
            if (!slot.IsSubmitted || slot.HeaderPtr == 0)
            {
                continue;
            }

            var flags = Marshal.ReadInt32(slot.HeaderPtr, DwFlagsOffset);
            if ((flags & WhdrDone) != 0)
            {
                _ = waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, (uint)WaveHdrSize);
                slot.IsSubmitted = false;
            }
        }
    }

    private BufferSlot? FindFreeSlot()
    {
        foreach (var slot in _slots)
        {
            if (!slot.IsSubmitted)
            {
                return slot;
            }
        }

        return null;
    }

    private void StopLocked()
    {
        _active = false;
        var hWaveOut = _hWaveOut;
        var slots = _slots;
        _hWaveOut = 0;
        _slots = [];
        _blockAlign = 0;

        if (hWaveOut != 0)
        {
            try
            {
                _ = waveOutReset(hWaveOut);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Win32 waveOutReset threw during teardown.");
            }

            foreach (var slot in slots)
            {
                if (slot.HeaderPtr == 0)
                {
                    continue;
                }

                try
                {
                    var flags = Marshal.ReadInt32(slot.HeaderPtr, DwFlagsOffset);
                    if (slot.IsSubmitted || (flags & WhdrPrepared) != 0)
                    {
                        _ = waveOutUnprepareHeader(hWaveOut, slot.HeaderPtr, (uint)WaveHdrSize);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Win32 waveOutUnprepareHeader threw during teardown.");
                }
                finally
                {
                    slot.IsSubmitted = false;
                }
            }

            TryCloseWaveOut(hWaveOut);
        }

        FreeSlots(slots);
    }

    private void TryCloseWaveOut(nint hWaveOut)
    {
        try
        {
            _ = waveOutClose(hWaveOut);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Win32 waveOutClose threw during teardown.");
        }
    }

    private static BufferSlot[] AllocateSlots(int count, int dataCapacity)
    {
        var slots = new BufferSlot[count];
        for (var i = 0; i < count; i++)
        {
            var headerPtr = Marshal.AllocHGlobal(WaveHdrSize);
            try
            {
                var dataPtr = Marshal.AllocHGlobal(dataCapacity);
                try
                {
                    var initialHeader = new WaveHdr { lpData = dataPtr };
                    Marshal.StructureToPtr(initialHeader, headerPtr, fDeleteOld: false);
                    slots[i] = new BufferSlot(headerPtr, dataPtr, dataCapacity);
                }
                catch
                {
                    Marshal.FreeHGlobal(dataPtr);
                    throw;
                }
            }
            catch
            {
                Marshal.FreeHGlobal(headerPtr);
                FreeSlots(slots);
                throw;
            }
        }

        return slots;
    }

    private static void FreeSlots(BufferSlot[]? slots)
    {
        if (slots is null)
        {
            return;
        }

        foreach (var slot in slots)
        {
            if (slot is null)
            {
                continue;
            }

            if (slot.HeaderPtr != 0)
            {
                Marshal.FreeHGlobal(slot.HeaderPtr);
                slot.HeaderPtr = 0;
            }

            if (slot.DataPtr != 0)
            {
                Marshal.FreeHGlobal(slot.DataPtr);
                slot.DataPtr = 0;
            }

            slot.IsSubmitted = false;
        }
    }

    private static void CopyToUnmanaged(ReadOnlyMemory<byte> source, nint destination)
    {
        if (MemoryMarshal.TryGetArray(source, out var segment) && segment.Array is not null)
        {
            Marshal.Copy(segment.Array, segment.Offset, destination, segment.Count);
            return;
        }

        var copy = source.ToArray();
        Marshal.Copy(copy, 0, destination, copy.Length);
    }

    private sealed class BufferSlot(nint headerPtr, nint dataPtr, int dataCapacity)
    {
        public nint HeaderPtr { get; set; } = headerPtr;
        public nint DataPtr { get; set; } = dataPtr;
        public int DataCapacity { get; } = dataCapacity;
        public bool IsSubmitted { get; set; }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nint reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(
        out nint phwo,
        uint uDeviceID,
        ref WaveFormatEx pwfx,
        nint dwCallback,
        nint dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(nint hwo, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(nint hwo, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(nint hwo, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(nint hwo);

    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(nint hwo);
}
