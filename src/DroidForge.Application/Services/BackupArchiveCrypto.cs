using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET streaming AES-256-GCM + PBKDF2-SHA256 file codec (<c>DFENC1</c>) for password-protected
/// DroidForge backup archives. Uses constant 64 KiB chunk memory regardless of file size and authenticates
/// chunk ordering + EOF boundaries via GCM Associated Data so truncation or reordering is detected.
/// </summary>
public static class BackupArchiveCrypto
{
    public const string SchemeIdentifier = "AES-256-GCM-PBKDF2-SHA256";
    public const string EncryptedFileExtension = ".dfenc";
    public const int DefaultKdfIterations = 200_000;
    public const int ChunkSizeBytes = 64 * 1024;

    private static readonly byte[] MagicBytes = "DFENC1"u8.ToArray(); // 6 bytes
    private const byte FormatVersion = 1;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 6 + 1 + 4 + SaltSize + NonceSize + 4; // 43 bytes

    public static async Task EncryptFileAsync(
        string plaintextFilePath,
        string encryptedOutputPath,
        string backupId,
        string passphrase,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptedOutputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new ArgumentException("Encryption passphrase must not be empty.", nameof(passphrase));
        }

        await using var input = new FileStream(plaintextFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSizeBytes, useAsync: true);
        await using var output = new FileStream(encryptedOutputPath, FileMode.Create, FileAccess.Write, FileShare.None, ChunkSizeBytes, useAsync: true);
        await EncryptStreamAsync(input, output, backupId, passphrase, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static async Task EncryptStreamAsync(
        Stream plaintextStream,
        Stream cipherStream,
        string backupId,
        string passphrase,
        int kdfIterations = DefaultKdfIterations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plaintextStream);
        ArgumentNullException.ThrowIfNull(cipherStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new ArgumentException("Encryption passphrase must not be empty.", nameof(passphrase));
        }

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var baseNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = DeriveKey(passphrase, salt, kdfIterations);

        try
        {
            var header = new byte[HeaderSize];
            MagicBytes.CopyTo(header, 0);
            header[6] = FormatVersion;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(7, 4), kdfIterations);
            salt.CopyTo(header, 11);
            baseNonce.CopyTo(header, 11 + SaltSize);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(11 + SaltSize + NonceSize, 4), ChunkSizeBytes);

            await cipherStream.WriteAsync(header, cancellationToken).ConfigureAwait(false);

            using var aesGcm = new AesGcm(key, TagSize);
            var plainBuf = new byte[ChunkSizeBytes];
            var cipherBuf = new byte[ChunkSizeBytes];
            var chunkHeader = new byte[4 + TagSize];
            var nonce = new byte[NonceSize];
            ulong chunkIndex = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await ReadFullOrEofAsync(plaintextStream, plainBuf, cancellationToken).ConfigureAwait(false);

                // Look ahead 1 byte if we read full chunk so we know whether this chunk is final
                var isFinal = read < ChunkSizeBytes;
                byte? peekByte = null;
                if (!isFinal)
                {
                    var probe = new byte[1];
                    var probeRead = await plaintextStream.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
                    if (probeRead == 0)
                    {
                        isFinal = true;
                    }
                    else
                    {
                        peekByte = probe[0];
                    }
                }

                DeriveChunkNonce(baseNonce, chunkIndex, nonce);
                var aad = BuildAad(backupId, chunkIndex, isFinal);
                aesGcm.Encrypt(nonce, plainBuf.AsSpan(0, read), cipherBuf.AsSpan(0, read), chunkHeader.AsSpan(4, TagSize), aad);
                BinaryPrimitives.WriteInt32LittleEndian(chunkHeader.AsSpan(0, 4), read);

                await cipherStream.WriteAsync(chunkHeader, cancellationToken).ConfigureAwait(false);
                if (read > 0)
                {
                    await cipherStream.WriteAsync(cipherBuf.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                chunkIndex++;
                if (isFinal)
                {
                    break;
                }

                // Move peeked byte to start of next chunk buffer for next iteration
                if (peekByte is { } b)
                {
                    plainBuf[0] = b;
                    var rest = await ReadUpToAsync(plaintextStream, plainBuf.AsMemory(1, ChunkSizeBytes - 1), cancellationToken).ConfigureAwait(false);
                    var nextLen = 1 + rest;
                    var nextIsFinal = nextLen < ChunkSizeBytes;
                    if (!nextIsFinal)
                    {
                        var probe2 = new byte[1];
                        var pr2 = await plaintextStream.ReadAsync(probe2, cancellationToken).ConfigureAwait(false);
                        if (pr2 == 0)
                        {
                            nextIsFinal = true;
                        }
                        else
                        {
                            // Push-back workaround: keep loop uniform instead — re-encrypt cleanly below!
                            DeriveChunkNonce(baseNonce, chunkIndex, nonce);
                            var aad2 = BuildAad(backupId, chunkIndex, isFinal: false);
                            aesGcm.Encrypt(nonce, plainBuf.AsSpan(0, nextLen), cipherBuf.AsSpan(0, nextLen), chunkHeader.AsSpan(4, TagSize), aad2);
                            BinaryPrimitives.WriteInt32LittleEndian(chunkHeader.AsSpan(0, 4), nextLen);
                            await cipherStream.WriteAsync(chunkHeader, cancellationToken).ConfigureAwait(false);
                            await cipherStream.WriteAsync(cipherBuf.AsMemory(0, nextLen), cancellationToken).ConfigureAwait(false);
                            chunkIndex++;

                            // Seed next iteration cleanly using buffered remainder helper
                            var rem = await EncryptRemainderWithInitialByteAsync(
                                plaintextStream, cipherStream, aesGcm, backupId, baseNonce, nonce, chunkIndex, probe2[0], cancellationToken).ConfigureAwait(false);
                            _ = rem;
                            break;
                        }
                    }

                    DeriveChunkNonce(baseNonce, chunkIndex, nonce);
                    var finalAad = BuildAad(backupId, chunkIndex, isFinal: true);
                    aesGcm.Encrypt(nonce, plainBuf.AsSpan(0, nextLen), cipherBuf.AsSpan(0, nextLen), chunkHeader.AsSpan(4, TagSize), finalAad);
                    BinaryPrimitives.WriteInt32LittleEndian(chunkHeader.AsSpan(0, 4), nextLen);
                    await cipherStream.WriteAsync(chunkHeader, cancellationToken).ConfigureAwait(false);
                    await cipherStream.WriteAsync(cipherBuf.AsMemory(0, nextLen), cancellationToken).ConfigureAwait(false);
                    break;
                }
            }

            await cipherStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task<ulong> EncryptRemainderWithInitialByteAsync(
        Stream plaintextStream,
        Stream cipherStream,
        AesGcm aesGcm,
        string backupId,
        byte[] baseNonce,
        byte[] nonce,
        ulong chunkIndex,
        byte firstByte,
        CancellationToken cancellationToken)
    {
        var plainBuf = new byte[ChunkSizeBytes];
        var cipherBuf = new byte[ChunkSizeBytes];
        var chunkHeader = new byte[4 + TagSize];
        byte? pendingByte = firstByte;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int len;
            if (pendingByte is { } b)
            {
                plainBuf[0] = b;
                pendingByte = null;
                var rest = await ReadUpToAsync(plaintextStream, plainBuf.AsMemory(1, ChunkSizeBytes - 1), cancellationToken).ConfigureAwait(false);
                len = 1 + rest;
            }
            else
            {
                len = await ReadUpToAsync(plaintextStream, plainBuf, cancellationToken).ConfigureAwait(false);
            }

            var isFinal = len < ChunkSizeBytes;
            if (!isFinal)
            {
                var probe = new byte[1];
                var pr = await plaintextStream.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
                if (pr == 0) isFinal = true;
                else pendingByte = probe[0];
            }

            DeriveChunkNonce(baseNonce, chunkIndex, nonce);
            var aad = BuildAad(backupId, chunkIndex, isFinal);
            aesGcm.Encrypt(nonce, plainBuf.AsSpan(0, len), cipherBuf.AsSpan(0, len), chunkHeader.AsSpan(4, TagSize), aad);
            BinaryPrimitives.WriteInt32LittleEndian(chunkHeader.AsSpan(0, 4), len);
            await cipherStream.WriteAsync(chunkHeader, cancellationToken).ConfigureAwait(false);
            if (len > 0)
            {
                await cipherStream.WriteAsync(cipherBuf.AsMemory(0, len), cancellationToken).ConfigureAwait(false);
            }

            chunkIndex++;
            if (isFinal)
            {
                return chunkIndex;
            }
        }
    }

    public static async Task DecryptFileAsync(
        string encryptedFilePath,
        string plaintextOutputPath,
        string backupId,
        string passphrase,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptedFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextOutputPath);
        await using var input = new FileStream(encryptedFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSizeBytes, useAsync: true);
        await using var output = new FileStream(plaintextOutputPath, FileMode.Create, FileAccess.Write, FileShare.None, ChunkSizeBytes, useAsync: true);
        await DecryptStreamAsync(input, output, backupId, passphrase, cancellationToken).ConfigureAwait(false);
    }

    public static async Task DecryptStreamAsync(
        Stream cipherStream,
        Stream plaintextDestination,
        string backupId,
        string passphrase,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cipherStream);
        ArgumentNullException.ThrowIfNull(plaintextDestination);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new ArgumentException("Decryption passphrase must not be empty.", nameof(passphrase));
        }

        var header = new byte[HeaderSize];
        var hRead = await ReadUpToAsync(cipherStream, header, cancellationToken).ConfigureAwait(false);
        if (hRead < HeaderSize || !header.AsSpan(0, 6).SequenceEqual(MagicBytes) || header[6] != FormatVersion)
        {
            throw new InvalidDataException("Not a valid DroidForge DFENC1 encrypted backup file.");
        }

        var kdfIterations = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(7, 4));
        var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(11 + SaltSize + NonceSize, 4));
        if (kdfIterations < 10_000 || kdfIterations > 2_000_000 || chunkSize is <= 0 or > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("Encrypted backup header parameters are out of valid bounds.");
        }

        var salt = header.AsSpan(11, SaltSize).ToArray();
        var baseNonce = header.AsSpan(11 + SaltSize, NonceSize).ToArray();
        var key = DeriveKey(passphrase, salt, kdfIterations);

        try
        {
            using var aesGcm = new AesGcm(key, TagSize);
            var chunkHeader = new byte[4 + TagSize];
            var cipherBuf = new byte[chunkSize];
            var plainBuf = new byte[chunkSize];
            var nonce = new byte[NonceSize];
            ulong chunkIndex = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chRead = await ReadUpToAsync(cipherStream, chunkHeader, cancellationToken).ConfigureAwait(false);
                if (chRead == 0 && chunkIndex == 0)
                {
                    throw new InvalidDataException("Encrypted file contains zero payload chunks.");
                }

                if (chRead < chunkHeader.Length)
                {
                    throw new CryptographicException("Truncated encrypted chunk header.");
                }

                var plainLen = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader.AsSpan(0, 4));
                if (plainLen < 0 || plainLen > chunkSize)
                {
                    throw new InvalidDataException($"Corrupted encrypted chunk length ({plainLen}).");
                }

                var got = plainLen > 0
                    ? await ReadUpToAsync(cipherStream, cipherBuf.AsMemory(0, plainLen), cancellationToken).ConfigureAwait(false)
                    : 0;
                if (got < plainLen)
                {
                    throw new CryptographicException("Truncated encrypted chunk payload.");
                }

                // Peek next header byte to verify whether EOF is authentic
                var peekNext = new byte[1];
                var hasMore = await cipherStream.ReadAsync(peekNext, cancellationToken).ConfigureAwait(false) > 0;
                var isFinal = !hasMore;

                DeriveChunkNonce(baseNonce, chunkIndex, nonce);
                var aad = BuildAad(backupId, chunkIndex, isFinal);
                aesGcm.Decrypt(nonce, cipherBuf.AsSpan(0, plainLen), chunkHeader.AsSpan(4, TagSize), plainBuf.AsSpan(0, plainLen), aad);

                if (plainLen > 0)
                {
                    await plaintextDestination.WriteAsync(plainBuf.AsMemory(0, plainLen), cancellationToken).ConfigureAwait(false);
                }

                if (isFinal)
                {
                    break;
                }

                // Decrypt remaining loop seeded with the peeked byte of next chunkHeader
                chunkIndex++;
                await DecryptRemainingWithInitialHeaderByteAsync(
                    cipherStream, plaintextDestination, aesGcm, backupId, baseNonce, nonce, chunkSize, chunkIndex, peekNext[0], cancellationToken).ConfigureAwait(false);
                break;
            }

            await plaintextDestination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task DecryptRemainingWithInitialHeaderByteAsync(
        Stream cipherStream,
        Stream plaintextDestination,
        AesGcm aesGcm,
        string backupId,
        byte[] baseNonce,
        byte[] nonce,
        int chunkSize,
        ulong chunkIndex,
        byte firstHeaderByte,
        CancellationToken cancellationToken)
    {
        var chunkHeader = new byte[4 + TagSize];
        var cipherBuf = new byte[chunkSize];
        var plainBuf = new byte[chunkSize];
        byte? pendingHeaderByte = firstHeaderByte;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pendingHeaderByte is { } b)
            {
                chunkHeader[0] = b;
                pendingHeaderByte = null;
                var rest = await ReadUpToAsync(cipherStream, chunkHeader.AsMemory(1, chunkHeader.Length - 1), cancellationToken).ConfigureAwait(false);
                if (1 + rest < chunkHeader.Length)
                {
                    throw new CryptographicException("Truncated encrypted chunk header.");
                }
            }
            else
            {
                var chRead = await ReadUpToAsync(cipherStream, chunkHeader, cancellationToken).ConfigureAwait(false);
                if (chRead < chunkHeader.Length)
                {
                    throw new CryptographicException("Truncated encrypted chunk header.");
                }
            }

            var plainLen = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader.AsSpan(0, 4));
            if (plainLen < 0 || plainLen > chunkSize)
            {
                throw new InvalidDataException($"Corrupted encrypted chunk length ({plainLen}).");
            }

            var got = plainLen > 0
                ? await ReadUpToAsync(cipherStream, cipherBuf.AsMemory(0, plainLen), cancellationToken).ConfigureAwait(false)
                : 0;
            if (got < plainLen)
            {
                throw new CryptographicException("Truncated encrypted chunk payload.");
            }

            var peekNext = new byte[1];
            var hasMore = await cipherStream.ReadAsync(peekNext, cancellationToken).ConfigureAwait(false) > 0;
            var isFinal = !hasMore;

            DeriveChunkNonce(baseNonce, chunkIndex, nonce);
            var aad = BuildAad(backupId, chunkIndex, isFinal);
            aesGcm.Decrypt(nonce, cipherBuf.AsSpan(0, plainLen), chunkHeader.AsSpan(4, TagSize), plainBuf.AsSpan(0, plainLen), aad);
            if (plainLen > 0)
            {
                await plaintextDestination.WriteAsync(plainBuf.AsMemory(0, plainLen), cancellationToken).ConfigureAwait(false);
            }

            if (isFinal)
            {
                break;
            }

            pendingHeaderByte = peekNext[0];
            chunkIndex++;
        }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt, int iterations)
    {
        var pwBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(pwBytes, salt, iterations, HashAlgorithmName.SHA256, 32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwBytes);
        }
    }

    private static void DeriveChunkNonce(ReadOnlySpan<byte> baseNonce, ulong chunkIndex, Span<byte> destinationNonce)
    {
        baseNonce.CopyTo(destinationNonce);
        var counterSpan = destinationNonce.Slice(4, 8);
        var existing = BinaryPrimitives.ReadUInt64LittleEndian(counterSpan);
        BinaryPrimitives.WriteUInt64LittleEndian(counterSpan, existing ^ chunkIndex);
    }

    private static byte[] BuildAad(string backupId, ulong chunkIndex, bool isFinal) =>
        Encoding.UTF8.GetBytes($"{backupId}:{chunkIndex}:{(isFinal ? 1 : 0)}");

    private static Task<int> ReadFullOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken ct) =>
        ReadUpToAsync(stream, buffer, ct);

    private static async Task<int> ReadUpToAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }
}
