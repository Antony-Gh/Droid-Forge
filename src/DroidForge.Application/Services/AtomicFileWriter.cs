using System.Text;

namespace DroidForge.Application.Services;

/// <summary>
/// Provides crash-safe atomic host file writes using a unique same-directory temporary file,
/// explicit stream flush, overwrite/non-overwrite replacement, and best-effort temporary cleanup.
/// </summary>
public static class AtomicFileWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static Task WriteAllBytesAsync(
        string destinationPath,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default) =>
        WriteWithStreamAsync(
            destinationPath,
            async (stream, ct) => await stream.WriteAsync(bytes, ct).ConfigureAwait(false),
            overwrite: true,
            cancellationToken);

    public static Task WriteAllTextAsync(
        string destinationPath,
        string content,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var bytes = (encoding ?? Utf8NoBom).GetBytes(content);
        return WriteAllBytesAsync(destinationPath, bytes, cancellationToken);
    }

    public static async Task WriteWithStreamAsync(
        string destinationPath,
        Func<Stream, CancellationToken, Task> writeAction,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(writeAction);

        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var fileName = Path.GetFileName(fullPath);
        var tempPath = Path.Combine(
            string.IsNullOrWhiteSpace(directory) ? "." : directory,
            $".{fileName}.{Guid.NewGuid():N}.droidforge.part");

        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                useAsync: true))
            {
                await writeAction(fs, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Never mask primary write or cancellation errors with temp cleanup failures.
                }
            }
        }
    }
}
