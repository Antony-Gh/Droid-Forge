using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Desktop.Services;

/// <summary>
/// Pure SVG path-data icon catalog for File Manager entries and storage roots.
/// Kept as platform-independent path strings so ViewModels stay completely decoupled
/// from Avalonia's render subsystem (converted lazily in XAML via <c>PathDataToGeometryConverter</c>).
/// </summary>
public static class FileManagerIconLibrary
{
    public const string Folder =
        "M10,4 H4 C2.9,4 2,4.9 2,6 V18 C2,19.1 2.9,20 4,20 H20 C21.1,20 22,19.1 22,18 V8 C22,6.9 21.1,6 20,6 H12 L10,4 Z";

    public const string Image =
        "M21,19 V5 C21,3.9 20.1,3 19,3 H5 C3.9,3 3,3.9 3,5 V19 C3,20.1 3.9,21 5,21 H19 C20.1,21 21,20.1 21,19 Z M8.5,13.5 L11,16.51 L14.5,12 L19,18 H5 L8.5,13.5 Z";

    public const string Video =
        "M18,4 L20,8 H17 L15,4 H13 L15,8 H12 L10,4 H8 L10,8 H7 L5,4 H4 C2.9,4 2,4.9 2,6 V18 C2,19.1 2.9,20 4,20 H20 C21.1,20 22,19.1 22,18 V4 H18 Z";

    public const string Audio =
        "M12,3 V13.55 C11.41,13.21 10.73,13 10,13 C7.79,13 6,14.79 6,17 C6,19.21 7.79,21 10,21 C12.21,21 14,19.21 14,17 V7 H18 V3 H12 Z";

    public const string AndroidApk =
        "M17.6,9.48 L19.44,6.3 C19.6,5.99 19.48,5.61 19.18,5.45 C18.88,5.29 18.5,5.41 18.34,5.71 L16.47,8.94 C15.13,8.33 13.61,8 12,8 C10.39,8 8.87,8.33 7.53,8.94 L5.66,5.71 C5.5,5.41 5.12,5.29 4.82,5.45 C4.52,5.61 4.4,5.99 4.56,6.3 L6.4,9.48 C3.3,11.25 1.28,14.44 1,18 H23 C22.72,14.44 20.7,11.25 17.6,9.48 Z M7,15.25 C6.31,15.25 5.75,14.69 5.75,14 C5.75,13.31 6.31,12.75 7,12.75 C7.69,12.75 8.25,13.31 8.25,14 C8.25,14.69 7.69,15.25 7,15.25 Z M17,15.25 C16.31,15.25 15.75,14.69 15.75,14 C15.75,13.31 16.31,12.75 17,12.75 C17.69,12.75 18.25,13.31 18.25,14 C18.25,14.69 17.69,15.25 17,15.25 Z";

    public const string Archive =
        "M20,6 H12 L10,4 H4 C2.9,4 2,4.9 2,6 V18 C2,19.1 2.9,20 4,20 H20 C21.1,20 22,19.1 22,18 V8 C22,6.9 21.1,6 20,6 Z M18,12 H16 V14 H18 V16 H16 V18 H14 V16 H16 V14 H14 V12 H16 V10 H14 V8 H16 V10 H18 V12 Z";

    public const string Document =
        "M14,2 H6 C4.9,2 4,2.9 4,4 V20 C4,21.1 4.9,22 6,22 H18 C19.1,22 20,21.1 20,20 V8 L14,2 Z M16,18 H8 V16 H16 V18 Z M16,14 H8 V12 H16 V14 Z M13,9 V3.5 L18.5,9 H13 Z";

    public const string Code =
        "M9.4,16.6 L4.8,12 L9.4,7.4 L8,6 L2,12 L8,18 L9.4,16.6 Z M14.6,16.6 L19.2,12 L14.6,7.4 L16,6 L22,12 L16,18 L14.6,16.6 Z";

    public const string Symlink =
        "M14,3 V5 H17.59 L7.76,14.83 L9.17,16.24 L19,6.41 V10 H21 V3 H14 Z M19,19 H5 V5 H12 V3 H5 C3.89,3 3,3.9 3,5 V19 C3,20.1 3.89,21 5,21 H19 C20.1,21 21,20.1 21,19 V12 H19 V19 Z";

    public const string SpecialDevice =
        "M19.14,12.94 C19.18,12.64 19.2,12.33 19.2,12 C19.2,11.68 19.18,11.36 19.13,11.06 L21.16,9.48 C21.34,9.34 21.39,9.07 21.28,8.87 L19.36,5.55 C19.24,5.33 18.99,5.26 18.77,5.33 L16.38,6.29 C15.88,5.91 15.35,5.59 14.76,5.35 L14.4,2.81 C14.36,2.57 14.16,2.4 13.92,2.4 H10.08 C9.84,2.4 9.65,2.57 9.61,2.81 L9.25,5.35 C8.66,5.59 8.12,5.92 7.63,6.29 L5.24,5.33 C5.02,5.25 4.77,5.33 4.65,5.55 L2.74,8.87 C2.62,9.08 2.66,9.34 2.86,9.48 L4.89,11.06 C4.84,11.36 4.8,11.69 4.8,12 C4.8,12.31 4.82,12.64 4.87,12.94 L2.84,14.52 C2.66,14.66 2.61,14.93 2.72,15.13 L4.64,18.45 C4.76,18.67 5.01,18.74 5.23,18.67 L7.62,17.71 C8.12,18.09 8.65,18.41 9.24,18.65 L9.6,21.19 C9.65,21.43 9.84,21.6 10.08,21.6 H13.92 C14.16,21.6 14.36,21.43 14.39,21.19 L14.75,18.65 C15.34,18.41 15.88,18.09 16.37,17.71 L18.76,18.67 C18.98,18.75 19.23,18.67 19.35,18.45 L21.27,15.13 C21.39,14.91 21.34,14.66 21.15,14.52 L19.14,12.94 Z M12,15.6 C10.02,15.6 8.4,13.98 8.4,12 C8.4,10.02 10.02,8.4 12,8.4 C13.98,8.4 15.6,10.02 15.6,12 C15.6,13.98 13.98,15.6 12,15.6 Z";

    public const string GenericFile =
        "M14,2 H6 C4.9,2 4,2.9 4,4 V20 C4,21.1 4.9,22 6,22 H18 C19.1,22 20,21.1 20,20 V8 L14,2 Z M13,9 V3.5 L18.5,9 H13 Z";

    // Storage Root Icons
    public const string InternalPhone =
        "M17,1.01 L7,1 C5.9,1 5,1.9 5,3 V21 C5,22.1 5.9,23 7,23 H17 C18.1,23 19,22.1 19,21 V3 C19,1.9 18.1,1.01 17,1.01 Z M17,19 H7 V5 H17 V19 Z";

    public const string SdCard =
        "M18,2 H10 L4.02,8 L4,20 C4,21.1 4.9,22 6,22 H18 C19.1,22 20,21.1 20,20 V4 C20,2.9 19.1,2 18,2 Z M12,8 H10 V4 H12 V8 Z M15,8 H13 V4 H15 V8 Z M18,8 H16 V4 H18 V8 Z";

    public const string SystemShield =
        "M12,1 L3,5 V11 C3,16.55 6.84,21.74 12,23 C17.16,21.74 21,16.55 21,11 V5 L12,1 Z M12,11.99 H19 C18.47,16.11 15.72,19.78 12,20.93 V12 H5 V6.3 L12,3.19 V11.99 Z";

    public const string SandboxLock =
        "M18,8 H17 V6 C17,3.24 14.76,1 12,1 C9.24,1 7,3.24 7,6 V8 H6 C4.9,8 4,8.9 4,10 V20 C4,21.1 4.9,22 6,22 H18 C19.1,22 20,21.1 20,20 V10 C20,8.9 19.1,8 18,8 Z M12,17 C10.9,17 10,16.1 10,15 C10,13.9 10.9,13 12,13 C13.1,13 14,13.9 14,15 C14,16.1 13.1,17 12,17 Z M15.1,8 H8.9 V6 C8.9,4.29 10.29,2.9 12,2.9 C13.71,2.9 15.1,4.29 15.1,6 V8 Z";

    public static string ForStorageRootData(StorageRootKind kind) => kind switch
    {
        StorageRootKind.InternalShared => InternalPhone,
        StorageRootKind.ExternalRemovable => SdCard,
        StorageRootKind.SystemRoot => SystemShield,
        StorageRootKind.AppSandbox => SandboxLock,
        _ => InternalPhone,
    };

    public static FileVisualCategory ClassifyEntry(AdbSyncEntry entry)
    {
        if (entry.IsDirectory)
        {
            return FileVisualCategory.Folder;
        }

        if (entry.IsSymlink)
        {
            return FileVisualCategory.Symlink;
        }

        if (!entry.IsRegularFile)
        {
            return FileVisualCategory.Special;
        }

        var ext = System.IO.Path.GetExtension(entry.Name).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".heic" or ".heif" or ".svg" or ".ico" => FileVisualCategory.Image,
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp" or ".m4v" or ".mts" => FileVisualCategory.Video,
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" or ".aac" or ".opus" => FileVisualCategory.Audio,
            ".apk" or ".apks" or ".xapk" or ".aab" or ".apex" => FileVisualCategory.Apk,
            ".zip" or ".tar" or ".gz" or ".tgz" or ".7z" or ".rar" or ".xz" or ".bz2" or ".img" => FileVisualCategory.Archive,
            ".pdf" or ".txt" or ".md" or ".doc" or ".docx" or ".rtf" or ".csv" or ".log" => FileVisualCategory.Document,
            ".json" or ".xml" or ".yaml" or ".yml" or ".prop" or ".conf" or ".ini" or ".sh" or ".cs" or ".kt" or ".java" or ".py" or ".js" or ".ts" or ".html" or ".css" or ".sql" => FileVisualCategory.Code,
            _ => FileVisualCategory.GenericFile,
        };
    }

    public static string ForCategoryData(FileVisualCategory category) => category switch
    {
        FileVisualCategory.Folder => Folder,
        FileVisualCategory.Image => Image,
        FileVisualCategory.Video => Video,
        FileVisualCategory.Audio => Audio,
        FileVisualCategory.Apk => AndroidApk,
        FileVisualCategory.Archive => Archive,
        FileVisualCategory.Document => Document,
        FileVisualCategory.Code => Code,
        FileVisualCategory.Symlink => Symlink,
        FileVisualCategory.Special => SpecialDevice,
        _ => GenericFile,
    };
}

public enum FileVisualCategory
{
    GenericFile = 0,
    Folder,
    Image,
    Video,
    Audio,
    Apk,
    Archive,
    Document,
    Code,
    Symlink,
    Special,
}
