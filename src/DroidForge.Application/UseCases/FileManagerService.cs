using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.UseCases;

/// <summary>
/// Application-layer Android File Manager service coordinating ADB Sync browsing/metadata,
/// storage root discovery, mount/scoped-storage capability reporting, and confirmation-gated
/// mutations executed exclusively through <see cref="IOperationEngine"/>.
/// </summary>
public interface IFileManagerService
{
    Task<Result<IReadOnlyList<StorageRootEntry>>> DiscoverStorageRootsAsync(
        string serial,
        bool includeAdvancedRoots = false,
        CancellationToken cancellationToken = default);

    Task<Result<DirectoryListingResult>> ListDirectoryAsync(
        string serial,
        RemotePath path,
        CancellationToken cancellationToken = default);

    Task<Result<AdbSyncEntry>> StatPathAsync(
        string serial,
        RemotePath path,
        bool followSymlinks = false,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(
        string serial,
        RemotePath parentDirectory,
        string folderName,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateFileAsync(
        string serial,
        RemotePath parentDirectory,
        string fileName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = $"Create file '{fileName}'",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result<RemotePath>.Failure(ErrorCode.CommandFailed, "CreateFileAsync is not supported by this file manager service.")));

    Task<(OperationRecord Record, Result<int> Outcome)> CopyAsync(
        string serial,
        IReadOnlyList<RemotePath> sourcePaths,
        RemotePath destinationDirectory,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Rename,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Copy Device Item(s)",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result<int>.Failure(ErrorCode.CommandFailed, "CopyAsync is not supported by this file manager service.")));

    Task<(OperationRecord Record, Result<int> Outcome)> MoveAsync(
        string serial,
        IReadOnlyList<RemotePath> sourcePaths,
        RemotePath destinationDirectory,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Move Device Item(s)",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.Medium,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result<int>.Failure(ErrorCode.CommandFailed, "MoveAsync is not supported by this file manager service.")));

    Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(
        string serial,
        RemotePath sourcePath,
        string newName,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(
        string serial,
        IReadOnlyList<RemotePath> targetPaths,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Expands selected remote files, folders (including hidden folders such as <c>.AME</c>), and symlinks
    /// into a validated, loop-safe <see cref="DownloadPlanResult"/> preserving relative directory hierarchy.
    /// </summary>
    async Task<Result<DownloadPlanResult>> PlanDownloadAsync(
        string serial,
        IReadOnlyList<RemotePath> targetPaths,
        CancellationToken cancellationToken = default)
    {
        if (targetPaths is null || targetPaths.Count == 0)
        {
            return Result<DownloadPlanResult>.Failure(ErrorCode.ValidationFailed, "Select at least one file or folder to download.");
        }

        var files = new List<DownloadFilePlanItem>();
        var directories = new List<DownloadDirectoryPlanItem>();
        var skipped = new List<string>();
        var warnings = new List<string>();
        var visitedDirs = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(RemotePath Dir, string[] Segments, int Depth)>();

        foreach (var target in targetPaths.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (target.IsRoot)
            {
                skipped.Add("Cannot download device root '/' directly.");
                continue;
            }

            if (!LocalDestinationGuard.TryValidateHostEntryName(target.FileName, out var nameErr))
            {
                skipped.Add($"Skipped '{target.Value}': {nameErr}");
                continue;
            }

            var stat = await StatPathAsync(serial, target, followSymlinks: true, cancellationToken).ConfigureAwait(false);
            if (!stat.IsSuccess)
            {
                return Result<DownloadPlanResult>.Failure(stat.Error);
            }

            if (!stat.Value.Exists)
            {
                return Result<DownloadPlanResult>.Failure(ErrorCode.CommandFailed, $"Remote item '{target.Value}' no longer exists.");
            }

            if (stat.Value.IsRegularFile)
            {
                files.Add(new DownloadFilePlanItem(target, [target.FileName], stat.Value.Size));
            }
            else if (stat.Value.IsDirectory)
            {
                if (visitedDirs.Add(target.Value))
                {
                    directories.Add(new DownloadDirectoryPlanItem(target, [target.FileName]));
                    queue.Enqueue((target, [target.FileName], 0));
                }
            }
            else
            {
                skipped.Add($"Skipped '{target.FileName}' ({stat.Value.Kind}).");
            }
        }

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (dir, segments, depth) = queue.Dequeue();
            if (depth >= 64)
            {
                warnings.Add($"Skipped subdirectories deeper than 64 levels under '{dir.Value}'.");
                continue;
            }

            var listing = await ListDirectoryAsync(serial, dir, cancellationToken).ConfigureAwait(false);
            if (!listing.IsSuccess)
            {
                return Result<DownloadPlanResult>.Failure(listing.Error);
            }

            if (listing.Value.Capability.AccessState == PathAccessState.Restricted)
            {
                warnings.Add($"Skipped restricted folder '{dir.Value}': {listing.Value.Capability.RestrictionNotice ?? "Access denied."}");
                continue;
            }

            foreach (var child in listing.Value.Entries)
            {
                if (!RemotePath.TryCreate(child.FullPath, out var childPath))
                {
                    continue;
                }

                if (!LocalDestinationGuard.TryValidateHostEntryName(child.Name, out var childErr))
                {
                    skipped.Add($"Skipped '{child.FullPath}': {childErr}");
                    continue;
                }

                var childSegments = segments.Append(child.Name).ToArray();
                if (child.IsSymlink)
                {
                    skipped.Add($"Skipped symbolic link '{child.FullPath}'.");
                }
                else if (child.IsRegularFile)
                {
                    files.Add(new DownloadFilePlanItem(childPath.Value, childSegments, child.Size));
                }
                else if (child.IsDirectory && visitedDirs.Add(childPath.Value.Value))
                {
                    directories.Add(new DownloadDirectoryPlanItem(childPath.Value, childSegments));
                    queue.Enqueue((childPath.Value, childSegments, depth + 1));
                }
            }
        }

        return Result<DownloadPlanResult>.Success(new DownloadPlanResult
        {
            Files = files,
            Directories = directories,
            SkippedReasons = skipped,
            Warnings = warnings,
        });
    }
}

public sealed class FileManagerService(
    IAdbSyncClient syncClient,
    IAdbFileMutationClient mutationClient,
    IDeviceRegistry deviceRegistry,
    IOperationEngine operationEngine,
    IConfirmationService? confirmationService = null) : IFileManagerService
{
    private static readonly RemotePath InternalSharedRoot = RemotePath.Create("/storage/emulated/0");
    private static readonly RemotePath StorageContainerPath = RemotePath.Create("/storage");
    private static readonly RemotePath AppSandboxRoot = RemotePath.Create("/data/data");

    public async Task<Result<IReadOnlyList<StorageRootEntry>>> DiscoverStorageRootsAsync(
        string serial,
        bool includeAdvancedRoots = false,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out var device);
        if (!ready.IsSuccess)
        {
            return Result<IReadOnlyList<StorageRootEntry>>.Failure(ready.Error);
        }

        var mountsRes = await mutationClient.GetMountsAsync(validatedSerial, cancellationToken).ConfigureAwait(false);
        var mounts = mountsRes.IsSuccess ? mountsRes.Value : [];

        var roots = new List<StorageRootEntry>();

        // 1. Primary Internal Shared Storage (/storage/emulated/0) — explicitly probed via ADB Sync STA2/STAT.
        var internalMount = FindMountForPath(mounts, InternalSharedRoot);
        var internalStat = await syncClient.StatAsync(validatedSerial, InternalSharedRoot, followSymlinks: true, cancellationToken)
            .ConfigureAwait(false);

        var internalState = ClassifyProbedAccess(internalStat, internalMount, isProtectedRoot: false);
        roots.Add(new StorageRootEntry
        {
            DisplayName = "Internal Shared Storage",
            Path = InternalSharedRoot,
            Kind = StorageRootKind.InternalShared,
            AccessState = internalState,
            MountInfo = internalMount,
            Space = device!.Info?.SharedStorage ?? device.Info?.Storage,
            Notes = BuildRootNotes(internalState, internalMount, isScopedRoot: false),
            RequiresAdvancedMode = false,
        });

        // 2. Discover removable external storage volumes under /storage/<VOLUME-ID> via ADB Sync LIST/LIS2.
        var storageChildren = await syncClient.ListDirectoryAsync(validatedSerial, StorageContainerPath, cancellationToken)
            .ConfigureAwait(false);
        if (storageChildren.IsSuccess)
        {
            foreach (var child in storageChildren.Value.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (child.Name.Equals("emulated", StringComparison.OrdinalIgnoreCase)
                    || child.Name.Equals("self", StringComparison.OrdinalIgnoreCase)
                    || child.Name.Equals("enc_emulated", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!child.IsDirectory && !child.IsSymlink)
                {
                    continue;
                }

                if (!RemotePath.TryCreate(child.FullPath, out var volPath))
                {
                    continue;
                }

                var volMount = FindMountForPath(mounts, volPath.Value);
                var volStat = await syncClient.StatAsync(validatedSerial, volPath.Value, followSymlinks: true, cancellationToken)
                    .ConfigureAwait(false);
                var volState = ClassifyProbedAccess(volStat, volMount, isProtectedRoot: false);

                roots.Add(new StorageRootEntry
                {
                    DisplayName = $"External Storage ({child.Name})",
                    Path = volPath.Value,
                    Kind = StorageRootKind.ExternalRemovable,
                    AccessState = volState,
                    MountInfo = volMount,
                    Notes = BuildRootNotes(volState, volMount, isScopedRoot: false),
                    RequiresAdvancedMode = false,
                });
            }
        }

        // 3. Advanced-mode discoverable roots — NEVER represented as universally writable or verified accessible.
        if (includeAdvancedRoots)
        {
            var rootMount = FindMountForPath(mounts, RemotePath.Root);
            roots.Add(new StorageRootEntry
            {
                DisplayName = "Device Root (/)",
                Path = RemotePath.Root,
                Kind = StorageRootKind.SystemRoot,
                AccessState = rootMount?.IsReadOnly == true ? PathAccessState.ReadOnly : PathAccessState.Unverified,
                MountInfo = rootMount,
                Notes = "System hierarchy. Most partitions are read-only or SELinux-restricted without root privileges.",
                RequiresAdvancedMode = true,
            });

            var appDataMount = FindMountForPath(mounts, AppSandboxRoot);
            roots.Add(new StorageRootEntry
            {
                DisplayName = "Private App Sandboxes (/data/data)",
                Path = AppSandboxRoot,
                Kind = StorageRootKind.AppSandbox,
                AccessState = PathAccessState.Restricted,
                MountInfo = appDataMount,
                Notes = "Protected by Android app sandboxing; inaccessible over standard ADB without root or debuggable 'run-as'.",
                RequiresAdvancedMode = true,
            });
        }

        return Result<IReadOnlyList<StorageRootEntry>>.Success(roots);
    }

    public async Task<Result<DirectoryListingResult>> ListDirectoryAsync(
        string serial,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
        if (!ready.IsSuccess)
        {
            return Result<DirectoryListingResult>.Failure(ready.Error);
        }

        var mountsRes = await mutationClient.GetMountsAsync(validatedSerial, cancellationToken).ConfigureAwait(false);
        var mounts = mountsRes.IsSuccess ? mountsRes.Value : [];
        var mount = FindMountForPath(mounts, path);
        var isScoped = IsScopedStoragePath(path);

        var statRes = await syncClient.StatAsync(validatedSerial, path, followSymlinks: true, cancellationToken)
            .ConfigureAwait(false);
        if (!statRes.IsSuccess)
        {
            if (statRes.Error.Code == ErrorCode.PermissionDenied)
            {
                return Result<DirectoryListingResult>.Success(BuildRestrictedListing(path, mount, isScoped, statRes.Error.Message));
            }

            return Result<DirectoryListingResult>.Failure(statRes.Error);
        }

        if (statRes.Value.Errno == 13) // POSIX EACCES
        {
            return Result<DirectoryListingResult>.Success(
                BuildRestrictedListing(path, mount, isScoped, "Android denied access to this directory (EACCES)."));
        }

        if (!statRes.Value.Exists)
        {
            return Result<DirectoryListingResult>.Failure(
                ErrorCode.CommandFailed,
                $"Directory '{path.Value}' does not exist on the device.");
        }

        if (!statRes.Value.IsDirectory)
        {
            return Result<DirectoryListingResult>.Failure(
                ErrorCode.ValidationFailed,
                $"Path '{path.Value}' is not a directory.");
        }

        var listRes = await syncClient.ListDirectoryWithMetadataAsync(validatedSerial, path, cancellationToken).ConfigureAwait(false);
        if (!listRes.IsSuccess)
        {
            if (listRes.Error.Code == ErrorCode.PermissionDenied)
            {
                return Result<DirectoryListingResult>.Success(BuildRestrictedListing(path, mount, isScoped, listRes.Error.Message));
            }

            return Result<DirectoryListingResult>.Failure(listRes.Error);
        }

        var listing = listRes.Value;
        if (IsAppSandboxRestricted(path) && listing.Entries.Count == 0)
        {
            return Result<DirectoryListingResult>.Success(BuildRestrictedListing(
                path,
                mount,
                isScoped: false,
                "Protected by Android app sandboxing; inaccessible over standard ADB without root or debuggable 'run-as'."));
        }

        var zeroEntryClass = ClassifyZeroEntryListing(mount, isScoped, listing);
        if (zeroEntryClass == ZeroEntryClassification.SilentAccessDenied)
        {
            var reason = isScoped
                ? "Android scoped storage denied access to this directory (adbd returned zero directory entries on a POSIX mount)."
                : "Android denied access to this directory (adbd returned zero directory entries on a POSIX mount; protected by Android permissions or SELinux).";
            return Result<DirectoryListingResult>.Success(BuildRestrictedListing(path, mount, isScoped, reason));
        }

        if (zeroEntryClass == ZeroEntryClassification.Indeterminate)
        {
            var reason = mount is null
                ? "Directory access is indeterminate (mount metadata unavailable and adbd returned zero entries). Modifications are disabled."
                : "Scoped-storage FUSE directory returned zero entries; empty vs access-restricted cannot be distinguished from ADB Sync alone. Modifications are disabled.";
            return Result<DirectoryListingResult>.Success(BuildIndeterminateListing(path, mount, isScoped, reason, statRes.Value.IsProtocolV2));
        }

        var isReadOnly = mount?.IsReadOnly == true || IsSystemReadOnlyHierarchy(path);
        var isUnverifiedMount = mount is null && !IsKnownSharedStoragePath(path);
        var accessState = isReadOnly
            ? PathAccessState.ReadOnly
            : isUnverifiedMount
                ? PathAccessState.Unverified
                : PathAccessState.Accessible;
        var canMutate = accessState == PathAccessState.Accessible && !IsAppSandboxRestricted(path);

        var sorted = listing.Entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var capability = new DirectoryCapabilityInfo
        {
            Path = path,
            AccessState = accessState,
            CanBrowse = true,
            CanCreateDirectory = canMutate,
            CanUpload = canMutate,
            CanRename = canMutate,
            CanDelete = canMutate,
            IsScopedStoragePath = isScoped,
            MountInfo = mount,
            RestrictionNotice = BuildDirectoryNotice(path, accessState, mount, isScoped),
        };

        return Result<DirectoryListingResult>.Success(new DirectoryListingResult
        {
            Path = path,
            Entries = sorted,
            Capability = capability,
            UsedProtocolV2 = statRes.Value.IsProtocolV2 || sorted.Any(e => e.IsProtocolV2),
        });
    }

    public async Task<Result<AdbSyncEntry>> StatPathAsync(
        string serial,
        RemotePath path,
        bool followSymlinks = false,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
        if (!ready.IsSuccess)
        {
            return Result<AdbSyncEntry>.Failure(ready.Error);
        }

        return await syncClient.StatAsync(validatedSerial, path, followSymlinks, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<DownloadPlanResult>> PlanDownloadAsync(
        string serial,
        IReadOnlyList<RemotePath> targetPaths,
        CancellationToken cancellationToken = default)
    {
        const int maxDepth = 64;
        const int maxPlannedItems = 50_000;

        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
        if (!ready.IsSuccess)
        {
            return Result<DownloadPlanResult>.Failure(ready.Error);
        }

        if (targetPaths is null || targetPaths.Count == 0)
        {
            return Result<DownloadPlanResult>.Failure(ErrorCode.ValidationFailed, "Select at least one file or folder to download.");
        }

        var distinctTargets = targetPaths.Distinct().ToArray();
        var mountsRes = await mutationClient.GetMountsAsync(validatedSerial, cancellationToken).ConfigureAwait(false);
        var mounts = mountsRes.IsSuccess ? mountsRes.Value : [];

        var files = new List<DownloadFilePlanItem>();
        var directories = new List<DownloadDirectoryPlanItem>();
        var skipped = new List<string>();
        var warnings = new List<string>();
        var visitedPaths = new HashSet<string>(StringComparer.Ordinal);
        var visitedInodes = new HashSet<(ulong DeviceId, ulong Inode)>();
        var queue = new Queue<(RemotePath Dir, string[] Segments, int Depth)>();

        foreach (var target in distinctTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (target.IsRoot)
            {
                skipped.Add("Cannot download device root '/' directly.");
                continue;
            }

            if (!LocalDestinationGuard.TryValidateHostEntryName(target.FileName, out var nameErr))
            {
                skipped.Add($"Skipped '{target.Value}': {nameErr}");
                continue;
            }

            var lstat = await syncClient.StatAsync(validatedSerial, target, followSymlinks: false, cancellationToken)
                .ConfigureAwait(false);
            if (!lstat.IsSuccess)
            {
                if (lstat.Error.Code == ErrorCode.PermissionDenied)
                {
                    skipped.Add($"Skipped '{target.Value}': {lstat.Error.Message}");
                    continue;
                }

                return Result<DownloadPlanResult>.Failure(lstat.Error);
            }

            if (!lstat.Value.Exists)
            {
                return Result<DownloadPlanResult>.Failure(ErrorCode.CommandFailed, $"Remote item '{target.Value}' no longer exists on the device.");
            }

            var effectiveEntry = lstat.Value;
            if (effectiveEntry.IsSymlink)
            {
                var targetStat = await syncClient.StatAsync(validatedSerial, target, followSymlinks: true, cancellationToken)
                    .ConfigureAwait(false);
                if (!targetStat.IsSuccess || !targetStat.Value.Exists)
                {
                    skipped.Add($"Skipped symbolic link '{target.FileName}' because its target does not exist or is inaccessible.");
                    continue;
                }

                effectiveEntry = targetStat.Value;
            }

            if (effectiveEntry.Errno == 13)
            {
                warnings.Add($"Access denied for '{target.Value}' (EACCES).");
                continue;
            }

            if (effectiveEntry.IsRegularFile)
            {
                files.Add(new DownloadFilePlanItem(target, [target.FileName], effectiveEntry.Size));
            }
            else if (effectiveEntry.IsDirectory)
            {
                if (IsAppSandboxRestricted(target))
                {
                    warnings.Add($"Folder '{target.Value}' lies within a restricted app sandbox and cannot be downloaded over standard ADB.");
                    continue;
                }

                if (visitedPaths.Add(target.Value))
                {
                    if (effectiveEntry.DeviceId is { } devId && effectiveEntry.Inode is { } inode && inode != 0)
                    {
                        visitedInodes.Add((devId, inode));
                    }

                    directories.Add(new DownloadDirectoryPlanItem(target, [target.FileName]));
                    queue.Enqueue((target, [target.FileName], 0));
                }
            }
            else
            {
                skipped.Add($"Skipped '{target.FileName}' ({effectiveEntry.Kind}) — only regular files and folders can be downloaded.");
            }
        }

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (files.Count + directories.Count >= maxPlannedItems)
            {
                warnings.Add($"Download expansion stopped at safety cap of {maxPlannedItems:N0} items.");
                break;
            }

            var (dir, segments, depth) = queue.Dequeue();
            if (depth >= maxDepth)
            {
                warnings.Add($"Skipped subdirectories deeper than {maxDepth} levels under '{dir.Value}'.");
                continue;
            }

            var listRes = await syncClient.ListDirectoryWithMetadataAsync(validatedSerial, dir, cancellationToken)
                .ConfigureAwait(false);
            if (!listRes.IsSuccess)
            {
                if (listRes.Error.Code == ErrorCode.PermissionDenied)
                {
                    warnings.Add($"Skipped restricted folder '{dir.Value}': {listRes.Error.Message}");
                    continue;
                }

                return Result<DownloadPlanResult>.Failure(listRes.Error);
            }

            var mount = FindMountForPath(mounts, dir);
            var isScoped = IsScopedStoragePath(dir);
            var zeroClass = ClassifyZeroEntryListing(mount, isScoped, listRes.Value);
            if (IsAppSandboxRestricted(dir) || zeroClass == ZeroEntryClassification.SilentAccessDenied)
            {
                warnings.Add($"Skipped access-restricted folder '{dir.Value}'.");
                continue;
            }

            foreach (var child in listRes.Value.Entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (files.Count + directories.Count >= maxPlannedItems)
                {
                    break;
                }

                if (!RemotePath.TryCreate(child.FullPath, out var childRemote))
                {
                    continue;
                }

                if (!LocalDestinationGuard.TryValidateHostEntryName(child.Name, out var childNameErr))
                {
                    skipped.Add($"Skipped '{childRemote.Value.Value}': {childNameErr}");
                    continue;
                }

                var childSegments = new string[segments.Length + 1];
                segments.CopyTo(childSegments, 0);
                childSegments[^1] = child.Name;

                if (child.IsSymlink)
                {
                    skipped.Add($"Skipped symbolic link '{childRemote.Value.Value}' inside folder.");
                    continue;
                }

                if (child.IsRegularFile)
                {
                    files.Add(new DownloadFilePlanItem(childRemote.Value, childSegments, child.Size));
                    continue;
                }

                if (child.IsDirectory)
                {
                    if (IsAppSandboxRestricted(childRemote.Value))
                    {
                        warnings.Add($"Skipped restricted app sandbox folder '{childRemote.Value.Value}'.");
                        continue;
                    }

                    if (child.DeviceId is { } cDev && child.Inode is { } cIno && cIno != 0
                        && !visitedInodes.Add((cDev, cIno)))
                    {
                        skipped.Add($"Skipped duplicate/looping directory '{childRemote.Value.Value}'.");
                        continue;
                    }

                    if (visitedPaths.Add(childRemote.Value.Value))
                    {
                        directories.Add(new DownloadDirectoryPlanItem(childRemote.Value, childSegments));
                        queue.Enqueue((childRemote.Value, childSegments, depth + 1));
                    }

                    continue;
                }

                skipped.Add($"Skipped special entry '{childRemote.Value.Value}' ({child.Kind}).");
            }
        }

        return Result<DownloadPlanResult>.Success(new DownloadPlanResult
        {
            Files = files,
            Directories = directories,
            SkippedReasons = skipped,
            Warnings = warnings,
        });
    }

    public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(
        string serial,
        RemotePath parentDirectory,
        string folderName,
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<RemotePath>
        {
            Name = $"Create Folder '{folderName}'",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(30),
            ValidateAsync = async ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
                if (!ready.IsSuccess)
                {
                    return ready;
                }

                if (!parentDirectory.TryCombine(folderName, out var target, out var nameError))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, nameError ?? "Folder name is invalid.");
                }

                if (target.Value.IsProtectedSystemRoot)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Cannot create protected root '{target.Value.Value}'.");
                }

                var writableCheck = await ValidatePathWritableAsync(validatedSerial, parentDirectory, ct).ConfigureAwait(false);
                if (!writableCheck.IsSuccess)
                {
                    return writableCheck;
                }

                var existing = await syncClient.StatAsync(validatedSerial, target.Value, followSymlinks: false, ct).ConfigureAwait(false);
                if (existing.IsSuccess && existing.Value.Exists)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"An item named '{folderName}' already exists in '{parentDirectory.Value}'.");
                }

                return Result.Success();
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var target = parentDirectory.Combine(folderName);
                ctx.ReportProgress(40, $"Creating directory '{target.Value}'...");
                var created = await mutationClient.CreateDirectoryAsync(validatedSerial, target, ctx.CancellationToken).ConfigureAwait(false);
                if (!created.IsSuccess)
                {
                    return Result<RemotePath>.Failure(created.Error);
                }

                ctx.LogInfo($"Created folder '{target.Value}'.");
                return Result<RemotePath>.Success(target);
            },
            VerifyAsync = async (ctx, createdPath) =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var verify = await syncClient.StatAsync(validatedSerial, createdPath, followSymlinks: true, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!verify.IsSuccess || !verify.Value.Exists || !verify.Value.IsDirectory)
                {
                    return Result.Failure(ErrorCode.VerificationFailed, $"Could not verify created directory '{createdPath.Value}'.");
                }

                return Result.Success();
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateFileAsync(
        string serial,
        RemotePath parentDirectory,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<RemotePath>
        {
            Name = $"Create File '{fileName}'",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(30),
            ValidateAsync = async ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
                if (!ready.IsSuccess)
                {
                    return ready;
                }

                if (!parentDirectory.TryCombine(fileName, out var target, out var nameError))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, nameError ?? "File name is invalid.");
                }

                if (target.Value.IsProtectedSystemRoot)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Cannot create protected root '{target.Value.Value}'.");
                }

                var writableCheck = await ValidatePathWritableAsync(validatedSerial, parentDirectory, ct).ConfigureAwait(false);
                if (!writableCheck.IsSuccess)
                {
                    return writableCheck;
                }

                var existing = await syncClient.StatAsync(validatedSerial, target.Value, followSymlinks: false, ct).ConfigureAwait(false);
                if (existing.IsSuccess && existing.Value.Exists)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"An item named '{fileName}' already exists in '{parentDirectory.Value}'.");
                }

                return Result.Success();
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var target = parentDirectory.Combine(fileName);
                ctx.ReportProgress(40, $"Creating file '{target.Value}'...");
                var created = await mutationClient.CreateFileAsync(validatedSerial, target, ctx.CancellationToken).ConfigureAwait(false);
                if (!created.IsSuccess)
                {
                    return Result<RemotePath>.Failure(created.Error);
                }

                ctx.LogInfo($"Created file '{target.Value}'.");
                return Result<RemotePath>.Success(target);
            },
            VerifyAsync = async (ctx, createdPath) =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var verify = await syncClient.StatAsync(validatedSerial, createdPath, followSymlinks: true, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!verify.IsSuccess || !verify.Value.Exists || !verify.Value.IsRegularFile)
                {
                    return Result.Failure(ErrorCode.VerificationFailed, $"Could not verify created file '{createdPath.Value}'.");
                }

                return Result.Success();
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<int> Outcome)> CopyAsync(
        string serial,
        IReadOnlyList<RemotePath> sourcePaths,
        RemotePath destinationDirectory,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Rename,
        CancellationToken cancellationToken = default) =>
        CopyOrMoveInternalAsync(serial, sourcePaths, destinationDirectory, isMove: false, conflictPolicy, cancellationToken);

    public Task<(OperationRecord Record, Result<int> Outcome)> MoveAsync(
        string serial,
        IReadOnlyList<RemotePath> sourcePaths,
        RemotePath destinationDirectory,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
        CancellationToken cancellationToken = default) =>
        CopyOrMoveInternalAsync(serial, sourcePaths, destinationDirectory, isMove: true, conflictPolicy, cancellationToken);

    private Task<(OperationRecord Record, Result<int> Outcome)> CopyOrMoveInternalAsync(
        string serial,
        IReadOnlyList<RemotePath> sourcePaths,
        RemotePath destinationDirectory,
        bool isMove,
        TransferConflictPolicy conflictPolicy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        var distinctSources = sourcePaths.Distinct().ToArray();
        var verb = isMove ? "Move" : "Copy";

        var definition = new OperationDefinition<int>
        {
            Name = distinctSources.Length == 1
                ? $"{verb} '{distinctSources[0].FileName}' → '{destinationDirectory.FileName}'"
                : $"{verb} {distinctSources.Length} Item(s) → '{destinationDirectory.FileName}'",
            Category = OperationCategory.FileTransfer,
            Risk = isMove ? RiskLevel.Medium : RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromMinutes(3),
            ValidateAsync = async ct =>
            {
                if (distinctSources.Length == 0)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Select at least one file or folder to {verb.ToLowerInvariant()}.");
                }

                var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
                if (!ready.IsSuccess)
                {
                    return ready;
                }

                var dstStat = await syncClient.StatAsync(validatedSerial, destinationDirectory, followSymlinks: true, ct).ConfigureAwait(false);
                if (!dstStat.IsSuccess || !dstStat.Value.Exists || !dstStat.Value.IsDirectory)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Destination '{destinationDirectory.Value}' is not an accessible directory.");
                }

                var dstWritable = await ValidatePathWritableAsync(validatedSerial, destinationDirectory, ct).ConfigureAwait(false);
                if (!dstWritable.IsSuccess)
                {
                    return dstWritable;
                }

                var checkedSourceParents = new HashSet<string>(StringComparer.Ordinal);
                foreach (var src in distinctSources)
                {
                    if (src.IsProtectedSystemRoot)
                    {
                        return Result.Failure(ErrorCode.ValidationFailed, $"Cannot {verb.ToLowerInvariant()} protected root '{src.Value}'.");
                    }

                    if (IsSameOrDescendant(destinationDirectory, src))
                    {
                        return Result.Failure(ErrorCode.ValidationFailed, $"Cannot {verb.ToLowerInvariant()} '{src.FileName}' into itself or one of its subdirectories.");
                    }

                    if (isMove && string.Equals(src.Parent.Value, destinationDirectory.Value, StringComparison.Ordinal))
                    {
                        return Result.Failure(ErrorCode.ValidationFailed, $"'{src.FileName}' is already inside '{destinationDirectory.Value}'.");
                    }

                    if (isMove && checkedSourceParents.Add(src.Parent.Value))
                    {
                        var srcWritable = await ValidatePathWritableAsync(validatedSerial, src.Parent, ct).ConfigureAwait(false);
                        if (!srcWritable.IsSuccess)
                        {
                            return srcWritable;
                        }
                    }

                    var srcStat = await syncClient.StatAsync(validatedSerial, src, followSymlinks: false, ct).ConfigureAwait(false);
                    if (!srcStat.IsSuccess || !srcStat.Value.Exists)
                    {
                        return Result.Failure(ErrorCode.ValidationFailed, $"Source item '{src.Value}' no longer exists.");
                    }

                    if (srcStat.Value.IsSymlink)
                    {
                        var resolvedTarget = await syncClient.StatAsync(validatedSerial, src, followSymlinks: true, ct).ConfigureAwait(false);
                        if (!resolvedTarget.IsSuccess || !resolvedTarget.Value.Exists)
                        {
                            return Result.Failure(
                                ErrorCode.ValidationFailed,
                                $"Symbolic link '{src.FileName}' has a broken or inaccessible target and cannot be {verb.ToLowerInvariant()}d safely.");
                        }
                    }
                }

                return Result.Success();
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var processed = 0;

                for (var i = 0; i < distinctSources.Length; i++)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    var src = distinctSources[i];
                    var pct = (int)Math.Round(((i + 0.5) / distinctSources.Length) * 90.0);
                    ctx.ReportProgress(pct, $"{(isMove ? "Moving" : "Copying")} '{src.FileName}' ({i + 1}/{distinctSources.Length})...");

                    var target = destinationDirectory.Combine(src.FileName);
                    var existing = await syncClient.StatAsync(validatedSerial, target, followSymlinks: false, ctx.CancellationToken).ConfigureAwait(false);
                    var targetExists = existing.IsSuccess && existing.Value.Exists;

                    if (targetExists)
                    {
                        if (conflictPolicy == TransferConflictPolicy.Skip)
                        {
                            ctx.LogInfo($"Skipped '{src.FileName}' because '{target.Value}' already exists.");
                            continue;
                        }

                        if (conflictPolicy == TransferConflictPolicy.Rename || (!isMove && string.Equals(src.Value, target.Value, StringComparison.Ordinal)))
                        {
                            var unique = await FindUniqueRemoteTargetAsync(validatedSerial, destinationDirectory, src.FileName, ctx.CancellationToken).ConfigureAwait(false);
                            if (!unique.IsSuccess)
                            {
                                return Result<int>.Failure(unique.Error);
                            }

                            target = unique.Value;
                        }
                        else if (conflictPolicy == TransferConflictPolicy.OverwriteWithConfirmation && confirmationService is not null)
                        {
                            if (target.IsProtectedSystemRoot)
                            {
                                return Result<int>.Failure(ErrorCode.PermissionDenied, $"Refusing to overwrite protected path '{target.Value}'.");
                            }

                            var approved = await confirmationService.ConfirmAsync(new ConfirmationRequest
                            {
                                Title = $"Overwrite Existing {(existing.Value.IsDirectory ? "Folder" : "File")}?",
                                Message = $"'{target.Value}' already exists on device.\n\nReplacing it will permanently delete the existing destination item before {verb.ToLowerInvariant()}ing '{src.FileName}'.",
                                Risk = RiskLevel.Medium,
                                DataLossPossible = true,
                                DeviceSerial = validatedSerial.Value,
                                ConfirmButtonText = "Overwrite",
                                Details = [$"Existing destination: {target.Value}", $"Source item: {src.Value}"],
                            }, ctx.CancellationToken).ConfigureAwait(false);

                            if (!approved)
                            {
                                return Result<int>.Failure(ErrorCode.ConfirmationDeclined, $"Overwrite declined for '{target.Value}'.");
                            }

                            var removeRes = existing.Value.IsDirectory
                                ? await mutationClient.DeleteDirectoryAsync(validatedSerial, target, ctx.CancellationToken).ConfigureAwait(false)
                                : await mutationClient.DeleteFileAsync(validatedSerial, target, ctx.CancellationToken).ConfigureAwait(false);
                            if (!removeRes.IsSuccess)
                            {
                                return Result<int>.Failure(removeRes.Error);
                            }
                        }
                        else
                        {
                            return Result<int>.Failure(
                                ErrorCode.ValidationFailed,
                                $"Destination '{target.Value}' already exists. Switch conflict policy to 'Keep both (rename)' or 'Skip existing', or remove the target first.");
                        }
                    }

                    var opRes = isMove
                        ? await mutationClient.RenameAsync(validatedSerial, src, target, ctx.CancellationToken).ConfigureAwait(false)
                        : await mutationClient.CopyAsync(validatedSerial, src, target, ctx.CancellationToken).ConfigureAwait(false);

                    if (!opRes.IsSuccess)
                    {
                        return Result<int>.Failure(opRes.Error);
                    }

                    var verifyDst = await syncClient.StatAsync(validatedSerial, target, followSymlinks: false, ctx.CancellationToken).ConfigureAwait(false);
                    if (!verifyDst.IsSuccess || !verifyDst.Value.Exists)
                    {
                        return Result<int>.Failure(ErrorCode.VerificationFailed, $"Could not verify {(isMove ? "moved" : "copied")} item at '{target.Value}'.");
                    }

                    if (isMove)
                    {
                        var verifySrcGone = await syncClient.StatAsync(validatedSerial, src, followSymlinks: false, ctx.CancellationToken).ConfigureAwait(false);
                        if (!verifySrcGone.IsSuccess || verifySrcGone.Value.Exists)
                        {
                            return Result<int>.Failure(ErrorCode.VerificationFailed, $"Move did not complete cleanly: source '{src.Value}' still exists.");
                        }
                    }

                    ctx.LogInfo($"{(isMove ? "Moved" : "Copied")} '{src.Value}' → '{target.Value}'.");
                    processed++;
                }

                return Result<int>.Success(processed);
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    private async Task<Result<RemotePath>> FindUniqueRemoteTargetAsync(
        DeviceSerial serial,
        RemotePath destinationDirectory,
        string originalName,
        CancellationToken ct)
    {
        // Preserve leading-dot names (e.g. ".AME" -> ".AME (1)" rather than " (1).AME").
        var dot = originalName.LastIndexOf('.');
        var stem = dot > 0 ? originalName[..dot] : originalName;
        var ext = dot > 0 ? originalName[dot..] : string.Empty;

        for (var i = 1; i <= 999; i++)
        {
            var candidateName = $"{stem} ({i}){ext}";
            if (!destinationDirectory.TryCombine(candidateName, out var candidate, out _))
            {
                continue;
            }

            var stat = await syncClient.StatAsync(serial, candidate.Value, followSymlinks: false, ct).ConfigureAwait(false);
            if (!stat.IsSuccess || !stat.Value.Exists)
            {
                return Result<RemotePath>.Success(candidate.Value);
            }
        }

        return Result<RemotePath>.Failure(ErrorCode.ValidationFailed, $"Could not allocate a unique filename for '{originalName}' in '{destinationDirectory.Value}'.");
    }

    private static bool IsSameOrDescendant(RemotePath candidate, RemotePath ancestor)
    {
        if (string.Equals(candidate.Value, ancestor.Value, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = ancestor.Value.EndsWith('/') ? ancestor.Value : ancestor.Value + "/";
        return candidate.Value.StartsWith(prefix, StringComparison.Ordinal);
    }

    public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(
        string serial,
        RemotePath sourcePath,
        string newName,
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<RemotePath>
        {
            Name = $"Rename '{sourcePath.FileName}' to '{newName}'",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(30),
            ValidateAsync = async ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
                if (!ready.IsSuccess)
                {
                    return ready;
                }

                if (sourcePath.IsProtectedSystemRoot)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Renaming protected root '{sourcePath.Value}' is prohibited.");
                }

                if (!sourcePath.Parent.TryCombine(newName, out var destination, out var nameError))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, nameError ?? "New name is invalid.");
                }

                if (string.Equals(sourcePath.Value, destination.Value.Value, StringComparison.Ordinal))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, "New name matches the existing name.");
                }

                var writableCheck = await ValidatePathWritableAsync(validatedSerial, sourcePath.Parent, ct).ConfigureAwait(false);
                if (!writableCheck.IsSuccess)
                {
                    return writableCheck;
                }

                var srcStat = await syncClient.StatAsync(validatedSerial, sourcePath, followSymlinks: false, ct).ConfigureAwait(false);
                if (!srcStat.IsSuccess || !srcStat.Value.Exists)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Source item '{sourcePath.Value}' no longer exists.");
                }

                var dstStat = await syncClient.StatAsync(validatedSerial, destination.Value, followSymlinks: false, ct).ConfigureAwait(false);
                if (dstStat.IsSuccess && dstStat.Value.Exists)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Target '{destination.Value.Value}' already exists.");
                }

                return Result.Success();
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var destination = sourcePath.Parent.Combine(newName);
                ctx.ReportProgress(45, $"Renaming '{sourcePath.FileName}' -> '{newName}'...");
                var renamed = await mutationClient.RenameAsync(validatedSerial, sourcePath, destination, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!renamed.IsSuccess)
                {
                    return Result<RemotePath>.Failure(renamed.Error);
                }

                ctx.LogInfo($"Renamed '{sourcePath.Value}' to '{destination.Value}'.");
                return Result<RemotePath>.Success(destination);
            },
            VerifyAsync = async (ctx, destination) =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                // Because 'mv -n' may exit 0 without moving if a race created the destination,
                // verify BOTH that destination exists AND that source has disappeared.
                var dstStat = await syncClient.StatAsync(validatedSerial, destination, followSymlinks: false, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!dstStat.IsSuccess || !dstStat.Value.Exists)
                {
                    return Result.Failure(ErrorCode.VerificationFailed, $"Could not verify renamed item at '{destination.Value}'.");
                }

                var srcStat = await syncClient.StatAsync(validatedSerial, sourcePath, followSymlinks: false, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!srcStat.IsSuccess || srcStat.Value.Exists)
                {
                    return Result.Failure(
                        ErrorCode.VerificationFailed,
                        $"Rename did not complete cleanly: source '{sourcePath.Value}' still exists (destination may already have existed).");
                }

                return Result.Success();
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(
        string serial,
        IReadOnlyList<RemotePath> targetPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetPaths);

        var distinctTargets = targetPaths.Distinct().ToArray();
        var deviceDisplay = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal))?.DisplayName ?? serial;
        var previewLines = distinctTargets.Take(5).Select(p => $"Target: {p.Value}").ToList();
        if (distinctTargets.Length > 5)
        {
            previewLines.Add($"... and {distinctTargets.Length - 5} more item(s).");
        }

        previewLines.Add("Data loss: Permanent. Deleted files on Android shared storage cannot be recovered from a recycle bin.");
        previewLines.Add("Recursive directory warning: Deleting a directory permanently removes all files and subdirectories inside it (symbolic links are unlinked without following targets).");

        var definition = new OperationDefinition<int>
        {
            Name = distinctTargets.Length == 1
                ? $"Delete '{distinctTargets[0].FileName}'"
                : $"Delete {distinctTargets.Length} Device Item(s)",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.High,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromMinutes(2),
            Confirmation = new ConfirmationRequest
            {
                Title = distinctTargets.Length == 1 ? "Confirm Permanent Deletion" : $"Confirm Permanent Deletion ({distinctTargets.Length} items)",
                Message = distinctTargets.Length == 1
                    ? $"Permanently delete '{distinctTargets[0].Value}' from '{deviceDisplay}'?"
                    : $"Permanently delete {distinctTargets.Length} selected items from '{deviceDisplay}'?",
                Risk = RiskLevel.High,
                DataLossPossible = true,
                ConfirmButtonText = "Delete Permanently",
                DeviceSerial = serial,
                DeviceName = deviceDisplay,
                Details = previewLines,
            },
            ValidateAsync = async ct =>
            {
                if (distinctTargets.Length == 0)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, "Select at least one remote file or folder to delete.");
                }

                var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
                if (!ready.IsSuccess)
                {
                    return ready;
                }

                foreach (var target in distinctTargets)
                {
                    if (target.IsProtectedSystemRoot)
                    {
                        return Result.Failure(
                            ErrorCode.ValidationFailed,
                            $"Deleting protected Android system/storage root '{target.Value}' is strictly prohibited.");
                    }

                    if (IsSystemReadOnlyHierarchy(target) || IsAppSandboxRestricted(target))
                    {
                        return Result.Failure(
                            ErrorCode.PermissionDenied,
                            $"Deleting protected or sandboxed Android path '{target.Value}' is prohibited.");
                    }

                    var writableCheck = await ValidatePathWritableAsync(validatedSerial, target.Parent, ct).ConfigureAwait(false);
                    if (!writableCheck.IsSuccess)
                    {
                        return writableCheck;
                    }

                    if (!IsKnownSharedStoragePath(target))
                    {
                        var targetStat = await syncClient.StatAsync(validatedSerial, target, followSymlinks: false, ct).ConfigureAwait(false);
                        if (targetStat.IsSuccess && targetStat.Value.Exists && targetStat.Value.IsDirectory && !targetStat.Value.IsSymlink)
                        {
                            var targetWritable = await ValidatePathWritableAsync(validatedSerial, target, ct).ConfigureAwait(false);
                            if (!targetWritable.IsSuccess)
                            {
                                return targetWritable;
                            }
                        }
                    }
                }

                return Result.Success();
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var deletedCount = 0;

                for (var i = 0; i < distinctTargets.Length; i++)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    var target = distinctTargets[i];
                    var pct = (double)i * 100.0 / distinctTargets.Length;
                    ctx.ReportProgress(pct, $"Deleting {i + 1}/{distinctTargets.Length}: {target.FileName}...");

                    // Use LST2 (followSymlinks: false) so deleting a symlink to a directory invokes rm -f on the link itself!
                    var lstat = await syncClient.StatAsync(validatedSerial, target, followSymlinks: false, ctx.CancellationToken)
                        .ConfigureAwait(false);
                    if (!lstat.IsSuccess)
                    {
                        return Result<int>.Failure(lstat.Error);
                    }

                    if (!lstat.Value.Exists)
                    {
                        ctx.LogWarning($"Skipped '{target.Value}' because it no longer exists.");
                        continue;
                    }

                    // Strictly require lstat (followSymlinks: false) and NEVER recurse when IsSymlink is true.
                    var delRes = !lstat.Value.IsSymlink && lstat.Value.IsDirectory
                        ? await mutationClient.DeleteDirectoryAsync(validatedSerial, target, ctx.CancellationToken).ConfigureAwait(false)
                        : await mutationClient.DeleteFileAsync(validatedSerial, target, ctx.CancellationToken).ConfigureAwait(false);

                    if (!delRes.IsSuccess)
                    {
                        return Result<int>.Failure(delRes.Error);
                    }

                    deletedCount++;
                    ctx.LogInfo($"Deleted '{target.Value}'.");
                }

                return Result<int>.Success(deletedCount);
            },
            VerifyAsync = async (ctx, _) =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                foreach (var target in distinctTargets)
                {
                    var check = await syncClient.StatAsync(validatedSerial, target, followSymlinks: false, ctx.CancellationToken)
                        .ConfigureAwait(false);
                    if (check.IsSuccess && check.Value.Exists)
                    {
                        return Result.Failure(ErrorCode.VerificationFailed, $"Item '{target.Value}' still exists after deletion.");
                    }
                }

                return Result.Success();
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    private Result ValidateOnlineSystemDevice(string serial, out DeviceSerial validatedSerial, out AndroidDevice? device)
    {
        validatedSerial = default;
        device = null;

        if (!DeviceSerial.TryCreate(serial, out var parsed))
        {
            return Result.Failure(ErrorCode.InvalidArgument, "Target device serial is invalid.");
        }

        validatedSerial = parsed.Value;
        device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null)
        {
            return Result.Failure(ErrorCode.DeviceNotFound, "Target device is not currently connected.");
        }

        if (device.Engine != DeviceEngine.Adb)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"File Manager requires an online Android ADB session (current transport: {device.Engine} / {device.Mode}).");
        }

        if (device.Status is DeviceStatus.Unauthorized or DeviceStatus.Authorizing)
        {
            return Result.Failure(ErrorCode.DeviceUnauthorized, "USB debugging is not authorized on this device.");
        }

        if (device.Status != DeviceStatus.Online)
        {
            return Result.Failure(ErrorCode.DeviceOffline, $"Target device is currently {device.Status}.");
        }

        if (device.Mode != DeviceMode.System)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"File Manager browsing is unavailable while the device is in {device.Mode} mode.");
        }

        return Result.Success();
    }

    private async Task<Result> ValidatePathWritableAsync(
        DeviceSerial serial,
        RemotePath directoryPath,
        CancellationToken cancellationToken)
    {
        if (IsSystemReadOnlyHierarchy(directoryPath))
        {
            return Result.Failure(
                ErrorCode.PermissionDenied,
                $"Path '{directoryPath.Value}' lies within a protected read-only system hierarchy.");
        }

        if (IsAppSandboxRestricted(directoryPath))
        {
            return Result.Failure(
                ErrorCode.PermissionDenied,
                $"Path '{directoryPath.Value}' lies within Android's private app sandbox and cannot be modified over standard ADB.");
        }

        StorageMountInfo? mount = null;
        var mountsRes = await mutationClient.GetMountsAsync(serial, cancellationToken).ConfigureAwait(false);
        if (mountsRes.IsSuccess)
        {
            mount = FindMountForPath(mountsRes.Value, directoryPath);
            if (mount is not null && mount.IsReadOnly)
            {
                return Result.Failure(
                    ErrorCode.PermissionDenied,
                    $"Mount '{mount.MountPoint}' ({mount.FilesystemType}) is mounted read-only.");
            }
        }

        if (mount is null && !IsKnownSharedStoragePath(directoryPath))
        {
            return Result.Failure(
                ErrorCode.PermissionDenied,
                $"Mount metadata for '{directoryPath.Value}' could not be verified (indeterminate access); modifications are blocked.");
        }

        var isScoped = IsScopedStoragePath(directoryPath);
        if (!IsKnownSharedStoragePath(directoryPath) || isScoped)
        {
            var probe = await syncClient.ListDirectoryWithMetadataAsync(serial, directoryPath, cancellationToken).ConfigureAwait(false);
            if (!probe.IsSuccess && probe.Error.Code == ErrorCode.PermissionDenied)
            {
                return Result.Failure(ErrorCode.PermissionDenied, probe.Error.Message);
            }

            if (probe.IsSuccess)
            {
                var zeroEntryClass = ClassifyZeroEntryListing(mount, isScoped, probe.Value);
                if (zeroEntryClass == ZeroEntryClassification.SilentAccessDenied)
                {
                    return Result.Failure(
                        ErrorCode.PermissionDenied,
                        $"Directory '{directoryPath.Value}' is inaccessible over ADB (protected by Android permissions or SELinux); modifications are blocked.");
                }

                if (zeroEntryClass == ZeroEntryClassification.Indeterminate)
                {
                    return Result.Failure(
                        ErrorCode.PermissionDenied,
                        $"Access to directory '{directoryPath.Value}' is indeterminate (empty vs restricted could not be distinguished); modifications are blocked.");
                }
            }
        }

        return Result.Success();
    }

    private enum ZeroEntryClassification
    {
        Normal = 0,
        SilentAccessDenied,
        Indeterminate,
    }

    /// <summary>
    /// Classifies an ADB Sync directory listing that returned zero entries and zero raw <c>DENT</c>/<c>DNT2</c>
    /// packets (not even <c>.</c> or <c>..</c>) using real <c>/proc/mounts</c> filesystem metadata:
    /// - Known POSIX non-FUSE mounts (<c>f2fs</c>, <c>ext4</c>, <c>sdcardfs</c>, <c>tmpfs</c>, etc.):
    ///   readable empty directories always emit <c>.</c> and <c>..</c>, so zero raw packets establishes silent <c>adbd</c> <c>EACCES</c>/SELinux denial.
    /// - Missing mount metadata or FUSE-backed scoped-storage paths:
    ///   FUSE omits <c>.</c> and <c>..</c>, so empty vs denied cannot be proven from <c>LIS2</c> alone; classified honestly as <see cref="ZeroEntryClassification.Indeterminate"/> (<c>Unverified</c>, mutations blocked).
    /// - Non-scoped FUSE shared storage (<c>/storage/emulated/0</c>): genuinely empty accessible user directory.
    /// </summary>
    private static ZeroEntryClassification ClassifyZeroEntryListing(
        StorageMountInfo? mount,
        bool isScoped,
        AdbSyncDirectoryListing listing)
    {
        if (listing.Entries.Count > 0 || listing.SawAnyRawEntry != false)
        {
            return ZeroEntryClassification.Normal;
        }

        if (mount is null)
        {
            return ZeroEntryClassification.Indeterminate;
        }

        var isFuseMount = string.Equals(mount.FilesystemType, "fuse", StringComparison.OrdinalIgnoreCase);
        if (isFuseMount)
        {
            return isScoped ? ZeroEntryClassification.Indeterminate : ZeroEntryClassification.Normal;
        }

        return ZeroEntryClassification.SilentAccessDenied;
    }

    private static DirectoryListingResult BuildIndeterminateListing(
        RemotePath path,
        StorageMountInfo? mount,
        bool isScoped,
        string reason,
        bool usedProtocolV2) => new()
        {
            Path = path,
            Entries = [],
            Capability = new DirectoryCapabilityInfo
            {
                Path = path,
                AccessState = PathAccessState.Unverified,
                CanBrowse = true,
                CanCreateDirectory = false,
                CanUpload = false,
                CanRename = false,
                CanDelete = false,
                IsScopedStoragePath = isScoped,
                MountInfo = mount,
                RestrictionNotice = reason,
            },
            UsedProtocolV2 = usedProtocolV2,
        };

    private static DirectoryListingResult BuildRestrictedListing(
        RemotePath path,
        StorageMountInfo? mount,
        bool isScoped,
        string reason) => new()
        {
            Path = path,
            Entries = [],
            Capability = new DirectoryCapabilityInfo
            {
                Path = path,
                AccessState = PathAccessState.Restricted,
                CanBrowse = false,
                CanCreateDirectory = false,
                CanUpload = false,
                CanRename = false,
                CanDelete = false,
                IsScopedStoragePath = isScoped,
                MountInfo = mount,
                RestrictionNotice = reason,
            },
            UsedProtocolV2 = false,
        };

    private static PathAccessState ClassifyProbedAccess(
        Result<AdbSyncEntry> statResult,
        StorageMountInfo? mount,
        bool isProtectedRoot)
    {
        if (!statResult.IsSuccess)
        {
            return statResult.Error.Code == ErrorCode.PermissionDenied
                ? PathAccessState.Restricted
                : PathAccessState.Unverified;
        }

        if (statResult.Value.Errno == 13)
        {
            return PathAccessState.Restricted;
        }

        if (!statResult.Value.Exists)
        {
            return PathAccessState.Unverified;
        }

        if (isProtectedRoot || mount?.IsReadOnly == true)
        {
            return PathAccessState.ReadOnly;
        }

        return PathAccessState.Accessible;
    }

    private static StorageMountInfo? FindMountForPath(IReadOnlyList<StorageMountInfo> mounts, RemotePath path) =>
        AndroidStoragePolicy.FindMountForPath(mounts, path);

    private static bool IsKnownSharedStoragePath(RemotePath path) =>
        AndroidStoragePolicy.IsKnownSharedStoragePath(path);

    private static bool IsScopedStoragePath(RemotePath path) =>
        AndroidStoragePolicy.IsScopedStoragePath(path);

    private static bool IsAppSandboxRestricted(RemotePath path) =>
        AndroidStoragePolicy.IsAppSandboxRestricted(path);

    private static bool IsSystemReadOnlyHierarchy(RemotePath path) =>
        AndroidStoragePolicy.IsSystemReadOnlyHierarchy(path);

    private static string? BuildRootNotes(PathAccessState state, StorageMountInfo? mount, bool isScopedRoot)
    {
        if (state == PathAccessState.Restricted)
        {
            return "Access restricted by Android permissions or scoped storage.";
        }

        if (mount is not null && !mount.SupportsFilesOver4Gb)
        {
            return $"Mounted as {mount.FilesystemType}: single files larger than 4 GiB are not supported.";
        }

        if (mount?.IsReadOnly == true)
        {
            return $"Mounted read-only ({mount.FilesystemType}).";
        }

        return isScopedRoot ? "Subject to Android scoped-storage restrictions." : null;
    }

    private static string? BuildDirectoryNotice(
        RemotePath path,
        PathAccessState state,
        StorageMountInfo? mount,
        bool isScoped)
    {
        if (state == PathAccessState.ReadOnly)
        {
            return mount is not null
                ? $"Read-only mount ({mount.MountPoint}, {mount.FilesystemType}). Modifications are disabled."
                : $"'{path.Value}' is a read-only system hierarchy. Modifications are disabled.";
        }

        if (mount is not null && !mount.SupportsFilesOver4Gb)
        {
            return $"FAT32 ({mount.FilesystemType}) mount: individual files over 4 GiB cannot be stored here.";
        }

        if (isScoped)
        {
            return "Android scoped-storage directory: visibility and write permissions vary by Android version and OEM policy.";
        }

        return null;
    }
}
