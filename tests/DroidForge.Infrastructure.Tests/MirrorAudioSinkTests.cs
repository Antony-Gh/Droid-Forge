using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Infrastructure.Mirror;
using DroidForge.Infrastructure.Processes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class MirrorAudioSinkTests : IDisposable
{
    private readonly string _tempDir;

    public MirrorAudioSinkTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"droidforge-audio-sink-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task NullMirrorAudioSink_PreservesMetadataAndCompletesLifecycleCleanly()
    {
        const string customReason = "Headless test runner audio disabled";
        await using var defaultSink = new NullMirrorAudioSink();
        await using var customSink = new NullMirrorAudioSink(customReason);

        Assert.False(defaultSink.IsAudioOutputActive);
        Assert.Equal("No host audio output backend active", defaultSink.MechanismDescription);
        Assert.False(customSink.IsAudioOutputActive);
        Assert.Equal(customReason, customSink.MechanismDescription);

        var startResult = await customSink.StartAsync(48_000, 2, 16);
        var writeResult = await customSink.WritePcmAsync(new byte[3840]);
        await customSink.StopAsync();
        await customSink.DisposeAsync();
        await customSink.DisposeAsync();

        Assert.True(startResult.IsSuccess);
        Assert.True(writeResult.IsSuccess);
        Assert.False(customSink.IsAudioOutputActive);
    }

    [Fact]
    public async Task MirrorAudioSinkFactory_RejectsNullLoggerFactoryAndCreatesPlatformSink()
    {
        Assert.Throws<ArgumentNullException>(() => new MirrorAudioSinkFactory(null!));

        using var registry = new ChildProcessRegistry(NullLogger<ChildProcessRegistry>.Instance);
        var factory = new MirrorAudioSinkFactory(NullLoggerFactory.Instance, registry);

        await using var sink = factory.CreateForCurrentPlatform();
        Assert.NotNull(sink);
        Assert.False(sink.IsAudioOutputActive);
        Assert.False(string.IsNullOrWhiteSpace(sink.MechanismDescription));

        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<WindowsWaveOutAudioSink>(sink);
        }
        else if (OperatingSystem.IsMacOS())
        {
            Assert.IsType<MacOsAudioQueueAudioSink>(sink);
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.IsType<LinuxAudioSink>(sink);
        }
        else
        {
            Assert.IsType<NullMirrorAudioSink>(sink);
        }
    }

    [Theory]
    [InlineData(0, 2, 16)]
    [InlineData(-48_000, 2, 16)]
    [InlineData(48_000, 0, 16)]
    [InlineData(48_000, 9, 16)]
    [InlineData(48_000, 16, 16)]
    [InlineData(48_000, 2, 8)]
    [InlineData(48_000, 2, 24)]
    [InlineData(48_000, 2, 32)]
    public void MirrorAudioSinkValidation_RejectsInvalidPcmFormats(int sampleRateHz, int channels, int bitsPerSample)
    {
        var result = MirrorAudioSinkValidation.ValidateFormat(sampleRateHz, channels, bitsPerSample);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, result.Error.Code);
    }

    [Fact]
    public void MirrorAudioSinkValidation_RejectsUnalignedPcmChunks()
    {
        Assert.True(MirrorAudioSinkValidation.ValidatePcmChunk(new byte[3840], blockAlign: 4).IsSuccess);
        Assert.True(MirrorAudioSinkValidation.ValidatePcmChunk(ReadOnlyMemory<byte>.Empty, blockAlign: 4).IsSuccess);

        foreach (var invalidLength in new[] { 1, 2, 3, 5, 10 })
        {
            var res = MirrorAudioSinkValidation.ValidatePcmChunk(new byte[invalidLength], blockAlign: 4);
            Assert.False(res.IsSuccess);
            Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
        }
    }

    [Theory]
    [InlineData(0, 2, 16)]
    [InlineData(48_000, 0, 16)]
    [InlineData(48_000, 16, 16)]
    [InlineData(48_000, 2, 8)]
    [InlineData(48_000, 2, 24)]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Verifies pure managed validation across all platform sinks on every CI host.")]
    public async Task AllPlatformSinks_StartAsync_RejectInvalidAudioFormats(int sampleRateHz, int channels, int bitsPerSample)
    {
        var factory = new MirrorAudioSinkFactory(NullLoggerFactory.Instance);
        await using var currentSink = factory.CreateForCurrentPlatform();
        await using var winSink = new WindowsWaveOutAudioSink(NullLogger<WindowsWaveOutAudioSink>.Instance);
        await using var macSink = new MacOsAudioQueueAudioSink(NullLogger<MacOsAudioQueueAudioSink>.Instance);
        await using var linuxSink = new LinuxAudioSink(NullLogger<LinuxAudioSink>.Instance, cliPlayerCandidates: []);

        IMirrorAudioSink[] sinks = [currentSink, winSink, macSink, linuxSink];
        foreach (var sink in sinks)
        {
            var result = await sink.StartAsync(sampleRateHz, channels, bitsPerSample);
            Assert.False(result.IsSuccess);
            Assert.Equal(ErrorCode.ValidationFailed, result.Error.Code);
            Assert.False(sink.IsAudioOutputActive);
        }
    }

    [Fact]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Verifies inactive WritePcmAsync and idempotent DisposeAsync without invoking OS native libraries.")]
    public async Task AllPlatformSinks_WritePcmAsync_ReturnsCancelledBeforeStartAndAfterDispose()
    {
        IMirrorAudioSink[] sinks =
        [
            new WindowsWaveOutAudioSink(NullLogger<WindowsWaveOutAudioSink>.Instance),
            new MacOsAudioQueueAudioSink(NullLogger<MacOsAudioQueueAudioSink>.Instance),
            new LinuxAudioSink(NullLogger<LinuxAudioSink>.Instance, cliPlayerCandidates: []),
        ];

        foreach (var sink in sinks)
        {
            var beforeStart = await sink.WritePcmAsync(new byte[4]);
            Assert.False(beforeStart.IsSuccess);
            Assert.Equal(ErrorCode.Cancelled, beforeStart.Error.Code);

            await sink.StopAsync();
            await sink.DisposeAsync();
            await sink.DisposeAsync();

            var afterDispose = await sink.WritePcmAsync(new byte[4]);
            Assert.False(afterDispose.IsSuccess);
            Assert.Equal(ErrorCode.Cancelled, afterDispose.Error.Code);

            var startAfterDispose = await sink.StartAsync(48_000, 2, 16);
            Assert.False(startAfterDispose.IsSuccess);
            Assert.Equal(ErrorCode.Cancelled, startAfterDispose.Error.Code);
        }
    }

    [Fact]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Tests pure managed Linux CLI ArgumentList builder across all hosts.")]
    public void LinuxAudioSink_BuildCliPlayerArguments_FormatsAllowlistedPlayersWithoutShell()
    {
        var pwCatArgs = LinuxAudioSink.BuildCliPlayerArguments("/usr/bin/pw-cat", 48_000, 2);
        Assert.NotNull(pwCatArgs);
        Assert.Equal(["--playback", "--raw", "--rate", "48000", "--channels", "2", "--format", "s16", "-"], pwCatArgs);

        var pacatArgs = LinuxAudioSink.BuildCliPlayerArguments("/usr/bin/pacat", 44_100, 2);
        Assert.NotNull(pacatArgs);
        Assert.Equal(["--playback", "--raw", "--rate=44100", "--channels=2", "--format=s16le", "--latency-msec=80"], pacatArgs);

        var aplayArgs = LinuxAudioSink.BuildCliPlayerArguments("/usr/bin/aplay", 48_000, 1);
        Assert.NotNull(aplayArgs);
        Assert.Equal(["-q", "-t", "raw", "-f", "S16_LE", "-r", "48000", "-c", "1", "-"], aplayArgs);

        foreach (var args in new[] { pwCatArgs, pacatArgs, aplayArgs })
        {
            Assert.DoesNotContain("-c", args.Where(a => a == "sh" || a == "bash"));
            Assert.DoesNotContain("sh", args);
            Assert.DoesNotContain("bash", args);
            Assert.DoesNotContain("cmd", args);
        }

        Assert.Null(LinuxAudioSink.BuildCliPlayerArguments("/bin/sh", 48_000, 2));
        Assert.Null(LinuxAudioSink.BuildCliPlayerArguments("/bin/bash", 48_000, 2));
        Assert.Null(LinuxAudioSink.BuildCliPlayerArguments("cmd.exe", 48_000, 2));
        Assert.Null(LinuxAudioSink.BuildCliPlayerArguments("", 48_000, 2));
    }

    [Fact]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Verifies graceful non-crashing Linux sink startup/teardown on Windows and headless CI.")]
    public async Task LinuxAudioSink_DegradesCleanlyWhenDaemonOrCliPlayersUnavailable()
    {
        var dummyPwCat = Path.Combine(_tempDir, "pw-cat");
        await File.WriteAllBytesAsync(dummyPwCat, []);

        using var registry = new ChildProcessRegistry(NullLogger<ChildProcessRegistry>.Instance);
        await using var emptyCandidatesSink = new LinuxAudioSink(
            NullLogger<LinuxAudioSink>.Instance,
            registry,
            cliPlayerCandidates: []);

        var emptyResult = await emptyCandidatesSink.StartAsync(48_000, 2, 16);
        if (OperatingSystem.IsLinux())
        {
            Assert.True(emptyResult.IsSuccess || emptyResult.Error?.Code == ErrorCode.ToolNotFound);
        }
        else
        {
            Assert.False(emptyResult.IsSuccess);
            Assert.Equal(ErrorCode.ToolNotFound, emptyResult.Error.Code);
        }

        await emptyCandidatesSink.StopAsync();
        await emptyCandidatesSink.DisposeAsync();
        await emptyCandidatesSink.DisposeAsync();
        Assert.Equal(0, registry.ActiveCount);

        await using var dummyCandidateSink = new LinuxAudioSink(
            NullLogger<LinuxAudioSink>.Instance,
            registry,
            cliPlayerCandidates: [Path.Combine(_tempDir, "missing-pacat"), dummyPwCat]);

        var dummyResult = await dummyCandidateSink.StartAsync(48_000, 2, 16);
        if (!OperatingSystem.IsLinux())
        {
            Assert.False(dummyResult.IsSuccess);
            Assert.Equal(ErrorCode.ToolNotFound, dummyResult.Error.Code);
        }

        await dummyCandidateSink.DisposeAsync();
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Verifies graceful Windows and macOS sink lifecycle and bounded-overflow behavior without requiring physical speakers.")]
    public async Task NativePlatformSinks_StartWriteAndTearDownWithoutUnhandledExceptions()
    {
        var factory = new MirrorAudioSinkFactory(NullLoggerFactory.Instance);
        await using var platformSink = factory.CreateForCurrentPlatform();

        var startResult = await platformSink.StartAsync(48_000, 2, 16);
        if (startResult.IsSuccess)
        {
            Assert.True(platformSink.IsAudioOutputActive);

            var unalignedResult = await platformSink.WritePcmAsync(new byte[3]);
            Assert.False(unalignedResult.IsSuccess);
            Assert.Equal(ErrorCode.ValidationFailed, unalignedResult.Error.Code);

            // Feed 12 x 16 KiB silent PCM buffers to exercise bounded ring/queue saturation without blocking.
            var silentChunk = new byte[16_384];
            for (var i = 0; i < 12; i++)
            {
                var writeResult = await platformSink.WritePcmAsync(silentChunk);
                Assert.True(writeResult.IsSuccess);
            }
        }
        else
        {
            Assert.False(platformSink.IsAudioOutputActive);
            Assert.Contains(startResult.Error.Code, new[] { ErrorCode.ToolNotFound, ErrorCode.ToolStartFailed });
        }

        await platformSink.StopAsync();
        Assert.False(platformSink.IsAudioOutputActive);
        await platformSink.DisposeAsync();
        await platformSink.DisposeAsync();

        if (!OperatingSystem.IsMacOS())
        {
            await using var macSink = new MacOsAudioQueueAudioSink(NullLogger<MacOsAudioQueueAudioSink>.Instance);
            var macStart = await macSink.StartAsync(48_000, 2, 16);
            Assert.False(macStart.IsSuccess);
            Assert.Equal(ErrorCode.ToolNotFound, macStart.Error.Code);
            await macSink.DisposeAsync();
        }
    }

    [Fact]
    public void AudioSinkTypes_ContainZeroUnmanagedPointerTypesOrUnsafeSignatures()
    {
        Type[] sinkTypes =
        [
            typeof(NullMirrorAudioSink),
            typeof(MirrorAudioSinkFactory),
            typeof(WindowsWaveOutAudioSink),
            typeof(MacOsAudioQueueAudioSink),
            typeof(LinuxAudioSink),
        ];

        const BindingFlags allMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var type in sinkTypes)
        {
            foreach (var field in type.GetFields(allMembers))
            {
                Assert.False(field.FieldType.IsPointer, $"{type.Name}.{field.Name} must not use unsafe pointer fields.");
            }

            foreach (var method in type.GetMethods(allMembers))
            {
                Assert.False(method.ReturnType.IsPointer, $"{type.Name}.{method.Name} must not return unsafe pointer types.");
                foreach (var param in method.GetParameters())
                {
                    Assert.False(param.ParameterType.IsPointer, $"{type.Name}.{method.Name} parameter {param.Name} must not use unsafe pointer types.");
                }
            }
        }
    }
}
