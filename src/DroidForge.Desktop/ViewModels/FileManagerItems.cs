using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.ViewModels;

/// <summary>Selectable Android storage root item displayed in the File Manager left pane.</summary>
public sealed partial class StorageRootItemViewModel : ViewModelBase
{
    private readonly Func<StorageRootItemViewModel, Task> _selectAction;

    public StorageRootItemViewModel(StorageRootEntry entry, Func<StorageRootItemViewModel, Task> selectAction)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _selectAction = selectAction ?? throw new ArgumentNullException(nameof(selectAction));

        AccessBadgeText = FormatAccessState(entry.AccessState);
        KindDisplay = entry.Kind switch
        {
            StorageRootKind.InternalShared => "Internal Shared",
            StorageRootKind.ExternalRemovable => "Removable Media",
            StorageRootKind.SystemRoot => "System Root",
            StorageRootKind.AppSandbox => "App Sandbox",
            _ => "Storage",
        };

        MountSummary = entry.MountInfo is not null
            ? $"{entry.MountInfo.FilesystemType} • {(entry.MountInfo.IsReadOnly ? "ro" : "rw")}"
            : string.Empty;

        SpaceSummary = entry.Space is { TotalBytes: > 0 } space
            ? $"{DisplayFormatters.FormatBytes(space.AvailableBytes)} free of {DisplayFormatters.FormatBytes(space.TotalBytes)}"
            : string.Empty;

        RootIconData = FileManagerIconLibrary.ForStorageRootData(entry.Kind);
        CompactToolTip = string.IsNullOrWhiteSpace(SpaceSummary)
            ? $"{entry.DisplayName}\n{entry.Path.Value} ({AccessBadgeText})"
            : $"{entry.DisplayName}\n{entry.Path.Value} ({AccessBadgeText})\n{SpaceSummary}";
    }

    public StorageRootEntry Entry { get; }

    public string RootIconData { get; }

    public string CompactToolTip { get; }

    public string DisplayName => Entry.DisplayName;

    public RemotePath Path => Entry.Path;

    public string PathDisplay => Entry.Path.Value;

    public string KindDisplay { get; }

    public PathAccessState AccessState => Entry.AccessState;

    public string AccessBadgeText { get; }

    public bool IsAccessible => AccessState == PathAccessState.Accessible;

    public bool IsReadOnly => AccessState == PathAccessState.ReadOnly;

    public bool IsRestricted => AccessState == PathAccessState.Restricted;

    public bool IsUnverified => AccessState == PathAccessState.Unverified;

    public string MountSummary { get; }

    public bool HasMountSummary => !string.IsNullOrWhiteSpace(MountSummary);

    public string SpaceSummary { get; }

    public bool HasSpaceSummary => !string.IsNullOrWhiteSpace(SpaceSummary);

    public string Notes => Entry.Notes ?? string.Empty;

    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);

    [ObservableProperty]
    private bool _isSelected;

    [RelayCommand]
    private Task SelectAsync() => _selectAction(this);

    public static string FormatAccessState(PathAccessState state) => state switch
    {
        PathAccessState.Accessible => "Accessible",
        PathAccessState.ReadOnly => "Read-Only",
        PathAccessState.Restricted => "Restricted",
        _ => "Unverified",
    };
}

/// <summary>Clickable ancestor segment in the File Manager breadcrumb bar.</summary>
public sealed partial class BreadcrumbSegmentViewModel : ViewModelBase
{
    private readonly Func<RemotePath, Task> _navigateAction;

    public BreadcrumbSegmentViewModel(string label, RemotePath path, bool isLast, Func<RemotePath, Task> navigateAction)
    {
        Label = label;
        Path = path;
        IsLast = isLast;
        _navigateAction = navigateAction ?? throw new ArgumentNullException(nameof(navigateAction));
    }

    public string Label { get; }

    public RemotePath Path { get; }

    public bool IsLast { get; }

    public bool ShowSeparator => !IsLast;

    [RelayCommand]
    private Task NavigateAsync() => _navigateAction(Path);
}

/// <summary>Presentation item for a single remote file, folder, or symlink entry returned by <c>IFileManagerService</c>.</summary>
public sealed partial class RemoteFileItemViewModel : ViewModelBase
{
    private readonly Func<RemoteFileItemViewModel, Task> _openAction;

    public RemoteFileItemViewModel(AdbSyncEntry entry, Func<RemoteFileItemViewModel, Task> openAction)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _openAction = openAction ?? throw new ArgumentNullException(nameof(openAction));

        TypeGlyph = entry.Kind switch
        {
            RemoteFileKind.Directory => "📁",
            RemoteFileKind.Symlink => "↪",
            RemoteFileKind.File => "📄",
            RemoteFileKind.CharacterDevice or RemoteFileKind.BlockDevice => "⚙",
            RemoteFileKind.Fifo or RemoteFileKind.Socket => "⇄",
            _ => "•",
        };

        TypeLabel = entry.Kind switch
        {
            RemoteFileKind.Directory => "Folder",
            RemoteFileKind.Symlink => "Symlink",
            RemoteFileKind.File => "File",
            RemoteFileKind.CharacterDevice => "Char Device",
            RemoteFileKind.BlockDevice => "Block Device",
            RemoteFileKind.Fifo => "FIFO",
            RemoteFileKind.Socket => "Socket",
            _ => "Unknown",
        };

        // Never fabricate sizes for directories or unknown kinds.
        SizeDisplay = entry.IsRegularFile
            ? DisplayFormatters.FormatBytes(entry.Size)
            : "—";

        ModifiedDisplay = entry.ModifiedAt is not null
            ? DisplayFormatters.FormatTimestamp(entry.ModifiedAt)
            : "Unavailable";

        ExtensionTag = ComputeExtensionTag(entry);
        VisualCategory = FileManagerIconLibrary.ClassifyEntry(entry);
        IconData = FileManagerIconLibrary.ForCategoryData(VisualCategory);
        PermissionsDisplay = FormatUnixPermissions(entry.Mode);
        ExactSizeDisplay = entry.IsRegularFile
            ? $"{DisplayFormatters.FormatBytes(entry.Size)} ({entry.Size:N0} bytes)"
            : "—";
    }

    public AdbSyncEntry Entry { get; }

    public FileVisualCategory VisualCategory { get; }

    public string IconData { get; }

    public bool IsImageFile => VisualCategory == FileVisualCategory.Image;

    public bool IsVideoFile => VisualCategory == FileVisualCategory.Video;

    public bool IsAudioFile => VisualCategory == FileVisualCategory.Audio;

    public bool IsApkFile => VisualCategory == FileVisualCategory.Apk;

    public bool IsArchiveFile => VisualCategory == FileVisualCategory.Archive;

    public bool IsCodeFile => VisualCategory == FileVisualCategory.Code;

    public bool IsDocumentFile => VisualCategory == FileVisualCategory.Document;

    public string Name => Entry.Name;

    public string FullPath => Entry.FullPath;

    public RemoteFileKind Kind => Entry.Kind;

    public bool IsDirectory => Entry.IsDirectory;

    public bool IsRegularFile => Entry.IsRegularFile;

    public bool IsSymlink => Entry.IsSymlink;

    public bool IsSpecialEntry => !Entry.IsDirectory && !Entry.IsRegularFile && !Entry.IsSymlink;

    public bool CanOpenInBrowser => Entry.IsDirectory || Entry.IsSymlink;

    public bool CanOpenFile => Entry.IsRegularFile;

    public bool CanOpenAny => CanOpenInBrowser || CanOpenFile;

    public long SizeBytes => Entry.IsRegularFile ? Entry.Size : 0;

    public DateTimeOffset? ModifiedAt => Entry.ModifiedAt;

    public string TypeGlyph { get; }

    public string TypeLabel { get; }

    public string ExtensionTag { get; }

    public string SizeDisplay { get; }

    public string ModifiedDisplay { get; }

    public string PermissionsDisplay { get; }

    public string ExactSizeDisplay { get; }

    public bool IsHidden => Name.StartsWith('.');

    public bool IsProtocolV2 => Entry.IsProtocolV2;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isDropTarget;

    [ObservableProperty]
    private bool _isCutPending;

    [ObservableProperty]
    private Avalonia.Media.IImage? _thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    public bool ShowVideoThumbnailOverlay => HasThumbnail && IsVideoFile;

    partial void OnThumbnailChanged(Avalonia.Media.IImage? oldValue, Avalonia.Media.IImage? newValue)
    {
        if (oldValue is IDisposable disposable && !ReferenceEquals(oldValue, newValue))
        {
            disposable.Dispose();
        }

        OnPropertyChanged(nameof(HasThumbnail));
        OnPropertyChanged(nameof(ShowVideoThumbnailOverlay));
    }

    public void DisposeThumbnail()
    {
        if (Thumbnail is IDisposable disposable)
        {
            Thumbnail = null;
            disposable.Dispose();
        }
        else
        {
            Thumbnail = null;
        }
    }

    [RelayCommand]
    private Task OpenAsync() => _openAction(this);

    private static string ComputeExtensionTag(AdbSyncEntry entry)
    {
        if (entry.IsDirectory)
        {
            return "DIR";
        }

        if (entry.IsSymlink)
        {
            return "LNK";
        }

        if (!entry.IsRegularFile)
        {
            return "DEV";
        }

        var ext = System.IO.Path.GetExtension(entry.Name).TrimStart('.');
        if (string.IsNullOrWhiteSpace(ext))
        {
            return "FILE";
        }

        return ext.Length > 4 ? ext[..4].ToUpperInvariant() : ext.ToUpperInvariant();
    }

    private static string FormatUnixPermissions(uint mode)
    {
        if (mode == 0)
        {
            return "Unavailable";
        }

        var perm = mode & 0x0FFFu;
        Span<char> chars = stackalloc char[9];
        chars[0] = (perm & 0x100) != 0 ? 'r' : '-';
        chars[1] = (perm & 0x080) != 0 ? 'w' : '-';
        chars[2] = (perm & 0x040) != 0 ? 'x' : '-';
        chars[3] = (perm & 0x020) != 0 ? 'r' : '-';
        chars[4] = (perm & 0x010) != 0 ? 'w' : '-';
        chars[5] = (perm & 0x008) != 0 ? 'x' : '-';
        chars[6] = (perm & 0x004) != 0 ? 'r' : '-';
        chars[7] = (perm & 0x002) != 0 ? 'w' : '-';
        chars[8] = (perm & 0x001) != 0 ? 'x' : '-';
        return $"{new string(chars)} ({Convert.ToString(perm, 8).PadLeft(4, '0')})";
    }
}

/// <summary>Sortable columns in the File Manager directory listing.</summary>
public enum FileSortColumn
{
    Name = 0,
    Type,
    Size,
    Modified,
}

/// <summary>Display option for explicit transfer conflict resolution policies.</summary>
public sealed record ConflictPolicyOption(TransferConflictPolicy Policy, string DisplayName, string Description)
{
    public override string ToString() => DisplayName;
}
