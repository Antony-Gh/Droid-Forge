using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class Gate2MountAndMutationTests
{
    [Fact]
    public void PosixShellEscaper_QuotesAdversarialCharactersAndRejectsControlCharacters()
    {
        var path = RemotePath.Create("/storage/emulated/0/My '26; rm -rf /; $(id) `uname`");
        var quoted = PosixShellEscaper.Quote(path);
        Assert.Equal("'/storage/emulated/0/My '\\''26; rm -rf /; $(id) `uname`'", quoted);

        Assert.Throws<ArgumentException>(() => PosixShellEscaper.QuoteRaw("/sdcard/bad\0null"));
        Assert.Throws<ArgumentException>(() => PosixShellEscaper.QuoteRaw("/sdcard/bad\nline"));
        Assert.Throws<ArgumentException>(() => PosixShellEscaper.QuoteRaw("/sdcard/bad\rreturn"));
    }

    [Fact]
    public void StorageMountParsers_ParsesProcMountsFallbackAndLongestPrefixLookup()
    {
        const string procMounts = """
            /dev/block/dm-0 / ext4 ro,seclabel,relatime 0 0
            /dev/block/dm-1 /system ext4 ro,seclabel,relatime 0 0
            /dev/block/sda32 /data f2fs rw,lazytime,seclabel,nosuid,nodev,noatime 0 0
            /dev/fuse /storage/emulated fuse rw,lazytime,nosuid,nodev,noexec,noatime,user_id=0 0 0
            /dev/block/vold/public:179,1 /storage/1A2B-3C4D vfat rw,dirsync,nosuid,nodev,noexec,noatime 0 0
            """;

        var mounts = StorageMountParsers.ParseProcMounts(procMounts);
        Assert.Equal(5, mounts.Count);

        var sysMount = StorageMountParsers.FindMountForPath(mounts, RemotePath.Create("/system/priv-app"));
        Assert.NotNull(sysMount);
        Assert.True(sysMount!.IsReadOnly);
        Assert.Equal("/system", sysMount.MountPoint);

        var emuMount = StorageMountParsers.FindMountForPath(mounts, RemotePath.Create("/storage/emulated/0/Download"));
        Assert.NotNull(emuMount);
        Assert.False(emuMount!.IsReadOnly);
        Assert.True(emuMount.IsNoExec);
        Assert.True(emuMount.IsNoAtime);
        Assert.True(emuMount.SupportsFilesOver4Gb);
        Assert.False(emuMount.SupportsSymbolicLinks);

        var sdMount = StorageMountParsers.FindMountForPath(mounts, RemotePath.Create("/storage/1A2B-3C4D/DCIM"));
        Assert.NotNull(sdMount);
        Assert.False(sdMount!.SupportsFilesOver4Gb);
        Assert.Equal("vfat", sdMount.FilesystemType);

        // Fallback `mount` output syntax
        const string mountCmd = "/dev/block/dm-0 on /vendor type ext4 (ro,seclabel,relatime)\n";
        var fallback = StorageMountParsers.ParseMountCommandOutput(mountCmd);
        var only = Assert.Single(fallback);
        Assert.Equal("/vendor", only.MountPoint);
        Assert.True(only.IsReadOnly);

        // Octal escape decoding (\040, \011, \012, \134) & strict path-boundary prefix matching
        Assert.Equal("a b\tc\nd\\e", StorageMountParsers.UnescapeProcMountPath(@"a\040b\011c\012d\134e"));

        // Mount point containing decoded newline (\012) is rejected safely during ParseProcMounts
        var withNewline = StorageMountParsers.ParseProcMounts("/dev/bad /mnt/a\\012b ext4 rw 0 0\n");
        Assert.Empty(withNewline);

        // Path boundary check: /storage/emulated2 must NOT match /storage/emulated!
        var boundaryMount = StorageMountParsers.FindMountForPath(mounts, RemotePath.Create("/storage/emulated2/file.txt"));
        Assert.NotNull(boundaryMount);
        Assert.Equal("/", boundaryMount!.MountPoint);
    }

    [Fact]
    public async Task AdbFileMutationClient_EnforcesProtectedRootsAndUsesExactQuotedArguments()
    {
        var runner = new RecordingMutationRunner();
        var client = new AdbFileMutationClient(new ReadyAdbRegistry(), runner, new DefaultSettings());
        var serial = DeviceSerial.Create("RF8N001");

        // Protected roots MUST be rejected BEFORE spawning any subprocess.
        var delRoot = await client.DeleteDirectoryAsync(serial, RemotePath.Create("/storage/emulated/0"));
        Assert.False(delRoot.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, delRoot.Error.Code);
        Assert.Empty(runner.Requests);

        var renameRoot = await client.RenameAsync(serial, RemotePath.Create("/sdcard"), RemotePath.Create("/sdcard2"));
        Assert.False(renameRoot.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, renameRoot.Error.Code);
        Assert.Empty(runner.Requests);

        // Safe mkdir, mv -n, rm -f, rm -rf use explicit -s <serial> and POSIX single-quoted paths.
        var target = RemotePath.Create("/storage/emulated/0/Download/Test 'A'");
        var renamed = RemotePath.Create("/storage/emulated/0/Download/Test 'B'");

        Assert.True((await client.CreateDirectoryAsync(serial, target)).IsSuccess);
        Assert.True((await client.RenameAsync(serial, target, renamed)).IsSuccess);
        Assert.True((await client.DeleteFileAsync(serial, renamed.Combine("a.txt"))).IsSuccess);
        Assert.True((await client.DeleteDirectoryAsync(serial, renamed)).IsSuccess);

        Assert.Equal(4, runner.Requests.Count);
        Assert.Equal(["-s", "RF8N001", "shell", "mkdir -p '/storage/emulated/0/Download/Test '\\''A'\\'''"], runner.Requests[0].Arguments);
        Assert.Equal(["-s", "RF8N001", "shell", "mv -n '/storage/emulated/0/Download/Test '\\''A'\\''' '/storage/emulated/0/Download/Test '\\''B'\\'''"], runner.Requests[1].Arguments);
        Assert.Equal(["-s", "RF8N001", "shell", "rm -f '/storage/emulated/0/Download/Test '\\''B'\\''/a.txt'"], runner.Requests[2].Arguments);
        Assert.Equal(["-s", "RF8N001", "shell", "rm -rf '/storage/emulated/0/Download/Test '\\''B'\\'''"], runner.Requests[3].Arguments);
    }

    private sealed class RecordingMutationRunner : IProcessRunner
    {
        public List<ProcessRequest> Requests { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ProcessResult { ExitCode = 0 });
        }
    }

    private sealed class ReadyAdbRegistry : IToolRegistry
    {
        private readonly ToolInfo _adb = new()
        {
            Kind = ToolKind.Adb,
            Status = ToolStatus.Available,
            Path = OperatingSystem.IsWindows() ? @"C:\Sdk\adb.exe" : "/usr/bin/adb",
            Version = "37.0.0",
        };
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => kind == ToolKind.Adb ? _adb : ToolInfo.NotChecked(ToolKind.Fastboot);
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolInfo>>([_adb]);
    }

    private sealed class DefaultSettings : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }
}
