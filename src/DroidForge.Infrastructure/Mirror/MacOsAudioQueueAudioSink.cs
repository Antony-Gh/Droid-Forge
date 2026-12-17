using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// macOS PCM audio output sink backed by built-in <c>AudioToolbox.framework</c> (<c>AudioQueue*</c>)
/// with bounded pre-allocated queue buffers and drop-on-overflow backpressure protection.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacOsAudioQueueAudioSink(ILogger<MacOsAudioQueueAudioSink> logger) : IMirrorAudioSink
{
    private const string AudioToolboxLib = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const uint AudioFormatLinearPcm = 0x6C70636D; // 'lpcm'
    private const uint LinearPcmFormatFlags = 12; // kAudioFormatFlagIsSignedInteger (4) | kAudioFormatFlagIsPacked (8)
    private const int BufferCount = 6;
    private const int BufferCapacityBytes = 16_384;

    private static readonly int AudioDataByteSizeOffset =
        (int)Marshal.OffsetOf<AudioQueueBuffer>(nameof(AudioQueueBuffer.mAudioDataByteSize));

    private readonly ILogger<MacOsAudioQueueAudioSink> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _bufferLock = new();
    private readonly Queue<nint> _freeBuffers = new(BufferCount);

    private nint _audioQueue;
    private nint _expectedQueue;
    private int _blockAlign;
    private bool _acceptingCallbacks;
    private AudioQueueOutputCallback? _outputCallbackKeepAlive;
    private volatile bool _active;
    private int _disposed;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AudioQueueOutputCallback(nint inUserData, nint inAQ, nint inBuffer);

    public bool IsAudioOutputActive => _active;

    public string MechanismDescription => _active
        ? "macOS AudioQueue (AudioToolbox.framework)"
        : "macOS AudioQueue (inactive)";

    public Task<Result> StartAsync(
        int sampleRateHz,
        int channels,
        int bitsPerSample,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "macOS audio sink has been disposed."));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "macOS audio sink start cancelled."));
        }

        var formatCheck = MirrorAudioSinkValidation.ValidateFormat(sampleRateHz, channels, bitsPerSample);
        if (!formatCheck.IsSuccess)
        {
            return Task.FromResult(formatCheck);
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "macOS audio sink has been disposed."));
            }

            if (_active || _audioQueue != 0)
            {
                return Task.FromResult(Result.Failure(ErrorCode.OperationConflict, "macOS audio sink is already active."));
            }

            var blockAlign = (uint)(channels * (bitsPerSample / 8));
            var asbd = new AudioStreamBasicDescription
            {
                mSampleRate = sampleRateHz,
                mFormatID = AudioFormatLinearPcm,
                mFormatFlags = LinearPcmFormatFlags,
                mBytesPerPacket = blockAlign,
                mFramesPerPacket = 1,
                mBytesPerFrame = blockAlign,
                mChannelsPerFrame = (uint)channels,
                mBitsPerChannel = (uint)bitsPerSample,
                mReserved = 0,
            };

            AudioQueueOutputCallback callback = OnBufferCompleted;
            _outputCallbackKeepAlive = callback;

            nint audioQueue;
            int newOutputStatus;
            try
            {
                newOutputStatus = AudioQueueNewOutput(ref asbd, callback, 0, 0, 0, 0, out audioQueue);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _outputCallbackKeepAlive = null;
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolNotFound, "macOS AudioToolbox framework is unavailable.", ex.Message));
            }

            if (newOutputStatus != 0 || audioQueue == 0)
            {
                _outputCallbackKeepAlive = null;
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolStartFailed, $"macOS AudioQueueNewOutput failed ({newOutputStatus})."));
            }

            lock (_bufferLock)
            {
                _expectedQueue = audioQueue;
                _acceptingCallbacks = true;
                _freeBuffers.Clear();
            }

            try
            {
                for (var i = 0; i < BufferCount; i++)
                {
                    var allocStatus = AudioQueueAllocateBuffer(audioQueue, BufferCapacityBytes, out var bufferPtr);
                    if (allocStatus != 0 || bufferPtr == 0)
                    {
                        CleanupQueueOnFailure(audioQueue);
                        return Task.FromResult(
                            Result.Failure(ErrorCode.ToolStartFailed, $"macOS AudioQueueAllocateBuffer failed ({allocStatus})."));
                    }

                    lock (_bufferLock)
                    {
                        _freeBuffers.Enqueue(bufferPtr);
                    }
                }

                var startStatus = AudioQueueStart(audioQueue, 0);
                if (startStatus != 0)
                {
                    CleanupQueueOnFailure(audioQueue);
                    return Task.FromResult(
                        Result.Failure(ErrorCode.ToolStartFailed, $"macOS AudioQueueStart failed ({startStatus})."));
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                CleanupQueueOnFailure(audioQueue);
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolNotFound, "macOS AudioToolbox framework is unavailable.", ex.Message));
            }

            _audioQueue = audioQueue;
            _blockAlign = (int)blockAlign;
            _active = true;
            _logger.LogDebug(
                "macOS AudioQueue audio sink started ({SampleRate} Hz, {Channels} ch, {BitsPerSample}-bit, {BufferCount}x{BufferBytes}B queue).",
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
            return ValueTask.FromResult(Result.Failure(ErrorCode.Cancelled, "macOS audio sink has been disposed."));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(Result.Failure(ErrorCode.Cancelled, "macOS audio write cancelled."));
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_active || _audioQueue == 0 || _blockAlign <= 0)
            {
                return ValueTask.FromResult(Result.Failure(ErrorCode.Cancelled, "macOS audio sink is not active."));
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
                var offset = 0;
                while (offset < pcmBytes.Length)
                {
                    nint bufPtr;
                    lock (_bufferLock)
                    {
                        if (!_freeBuffers.TryDequeue(out bufPtr))
                        {
                            bufPtr = 0;
                        }
                    }

                    if (bufPtr == 0)
                    {
                        _logger.LogDebug(
                            "macOS AudioQueue free buffers exhausted ({BufferCount} queued); dropping {RemainingBytes} stale PCM bytes.",
                            BufferCount,
                            pcmBytes.Length - offset);
                        return ValueTask.FromResult(Result.Success());
                    }

                    var bufferStruct = Marshal.PtrToStructure<AudioQueueBuffer>(bufPtr);
                    if (bufferStruct.mAudioData == 0)
                    {
                        RequeueBufferIfActive(bufPtr);
                        return ValueTask.FromResult(
                            Result.Failure(ErrorCode.CommandFailed, "macOS AudioQueueBuffer returned a null data pointer."));
                    }

                    var capacity = Math.Min(BufferCapacityBytes, (int)bufferStruct.mAudioDataBytesCapacity);
                    var maxPayload = (capacity / _blockAlign) * _blockAlign;
                    if (maxPayload <= 0)
                    {
                        RequeueBufferIfActive(bufPtr);
                        return ValueTask.FromResult(
                            Result.Failure(ErrorCode.ValidationFailed, "Audio frame alignment exceeds AudioQueueBuffer capacity."));
                    }

                    var chunkLength = Math.Min(maxPayload, pcmBytes.Length - offset);
                    CopyToUnmanaged(pcmBytes.Slice(offset, chunkLength), bufferStruct.mAudioData);
                    Marshal.WriteInt32(bufPtr, AudioDataByteSizeOffset, chunkLength);

                    var enqueueStatus = AudioQueueEnqueueBuffer(_audioQueue, bufPtr, 0, 0);
                    if (enqueueStatus != 0)
                    {
                        RequeueBufferIfActive(bufPtr);
                        return ValueTask.FromResult(
                            Result.Failure(ErrorCode.CommandFailed, $"macOS AudioQueueEnqueueBuffer failed ({enqueueStatus})."));
                    }

                    offset += chunkLength;
                }

                return ValueTask.FromResult(Result.Success());
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return ValueTask.FromResult(
                    Result.Failure(ErrorCode.ToolNotFound, "macOS AudioToolbox framework is unavailable.", ex.Message));
            }
        }
    }

    public Task StopAsync()
    {
        lock (_lifecycleLock)
        {
            StopLocked();
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            lock (_lifecycleLock)
            {
                StopLocked();
            }
        }

        return ValueTask.CompletedTask;
    }

    private void OnBufferCompleted(nint inUserData, nint inAQ, nint inBuffer)
    {
        if (inBuffer == 0)
        {
            return;
        }

        lock (_bufferLock)
        {
            if (_acceptingCallbacks && inAQ == _expectedQueue)
            {
                _freeBuffers.Enqueue(inBuffer);
            }
        }
    }

    private void RequeueBufferIfActive(nint bufPtr)
    {
        lock (_bufferLock)
        {
            if (_acceptingCallbacks)
            {
                _freeBuffers.Enqueue(bufPtr);
            }
        }
    }

    private void CleanupQueueOnFailure(nint audioQueue)
    {
        lock (_bufferLock)
        {
            _acceptingCallbacks = false;
            _expectedQueue = 0;
            _freeBuffers.Clear();
        }

        try
        {
            _ = AudioQueueDispose(audioQueue, true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "macOS AudioQueueDispose threw during startup failure cleanup.");
        }

        _outputCallbackKeepAlive = null;
    }

    private void StopLocked()
    {
        _active = false;
        var audioQueue = _audioQueue;
        _audioQueue = 0;
        _blockAlign = 0;

        lock (_bufferLock)
        {
            _acceptingCallbacks = false;
            _expectedQueue = 0;
            _freeBuffers.Clear();
        }

        if (audioQueue != 0)
        {
            try
            {
                _ = AudioQueueStop(audioQueue, true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "macOS AudioQueueStop threw during teardown.");
            }

            try
            {
                _ = AudioQueueDispose(audioQueue, true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "macOS AudioQueueDispose threw during teardown.");
            }
        }

        _outputCallbackKeepAlive = null;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double mSampleRate;
        public uint mFormatID;
        public uint mFormatFlags;
        public uint mBytesPerPacket;
        public uint mFramesPerPacket;
        public uint mBytesPerFrame;
        public uint mChannelsPerFrame;
        public uint mBitsPerChannel;
        public uint mReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioQueueBuffer
    {
        public uint mAudioDataBytesCapacity;
        public nint mAudioData;
        public uint mAudioDataByteSize;
        public nint mUserData;
        public uint mPacketDescriptionCapacity;
        public nint mPacketDescriptions;
        public uint mPacketDescriptionCount;
    }

    [DllImport(AudioToolboxLib)]
    private static extern int AudioQueueNewOutput(
        ref AudioStreamBasicDescription inFormat,
        AudioQueueOutputCallback inCallbackProc,
        nint inUserData,
        nint inCallbackRunLoop,
        nint inCallbackRunLoopMode,
        uint inFlags,
        out nint outAQ);

    [DllImport(AudioToolboxLib)]
    private static extern int AudioQueueAllocateBuffer(
        nint inAQ,
        uint inBufferByteSize,
        out nint outBuffer);

    [DllImport(AudioToolboxLib)]
    private static extern int AudioQueueEnqueueBuffer(
        nint inAQ,
        nint inBuffer,
        uint inNumPacketDescs,
        nint inPacketDescs);

    [DllImport(AudioToolboxLib)]
    private static extern int AudioQueueStart(
        nint inAQ,
        nint inStartTime);

    [DllImport(AudioToolboxLib)]
    private static extern int AudioQueueStop(
        nint inAQ,
        [MarshalAs(UnmanagedType.I1)] bool inImmediate);

    [DllImport(AudioToolboxLib)]
    private static extern int AudioQueueDispose(
        nint inAQ,
        [MarshalAs(UnmanagedType.I1)] bool inImmediate);
}
