using System.Security.Cryptography;
using System.Text;

namespace DroidForge.Application.Services;

/// <summary>Ephemeral Android 11+ Wireless Debugging QR pairing session payload.</summary>
public sealed record WirelessQrPairingPayload(
    string ServiceName,
    string Password,
    string QrText,
    DateTimeOffset ExpiresAt)
{
    public static WirelessQrPairingPayload CreateEphemeral(TimeSpan? lifetime = null, TimeProvider? timeProvider = null)
    {
        var idBytes = RandomNumberGenerator.GetBytes(5);
        var serviceName = "ADB_WIFI_" + Convert.ToHexStringLower(idBytes);

        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        Span<byte> rnd = stackalloc byte[10];
        RandomNumberGenerator.Fill(rnd);
        var passChars = new char[10];
        for (var i = 0; i < passChars.Length; i++)
        {
            passChars[i] = alphabet[rnd[i] % alphabet.Length];
        }

        var password = new string(passChars);
        var qrText = $"WIFI:T:ADB;S:{serviceName};P:{password};;";
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        return new WirelessQrPairingPayload(serviceName, password, qrText, now.Add(lifetime ?? TimeSpan.FromMinutes(3)));
    }
}

/// <summary>
/// Pure-.NET ISO/IEC 18004 QR Code matrix generator (Versions 1–6, ECC Level M, Byte mode)
/// with zero third-party dependencies.
/// </summary>
public static class QrCodeMatrixEncoder
{
    private readonly record struct VersionSpec(int Version, int DataCodewords, int EcPerBlock, int Blocks, int[] AlignCenters);

    private static readonly VersionSpec[] VersionsM =
    [
        new(1, 16, 10, 1, []),
        new(2, 28, 16, 1, [6, 18]),
        new(3, 44, 26, 1, [6, 22]),
        new(4, 64, 18, 2, [6, 26]),
        new(5, 86, 24, 2, [6, 30]),
        new(6, 108, 16, 4, [6, 34]),
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeMatrixEncoder()
    {
        var v = 1;
        for (var i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)v;
            GfLog[v] = (byte)i;
            v <<= 1;
            if ((v & 0x100) != 0)
            {
                v ^= 0x11D;
            }
        }

        for (var i = 255; i < 512; i++)
        {
            GfExp[i] = GfExp[i - 255];
        }
    }

    public static bool[,] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var dataBytes = Encoding.UTF8.GetBytes(text);

        VersionSpec? selected = null;
        foreach (var spec in VersionsM)
        {
            // Byte mode header: 4 bits mode (0100) + 8 bits len + payload + 4-bit terminator
            var maxBytes = spec.DataCodewords - 2;
            if (dataBytes.Length <= maxBytes)
            {
                selected = spec;
                break;
            }
        }

        if (selected is null)
        {
            throw new ArgumentException($"Payload length ({dataBytes.Length} B) exceeds QR v6-M capacity (106 B).", nameof(text));
        }

        var specVal = selected.Value;
        var codewords = BuildDataAndEcCodewords(dataBytes, specVal);
        var size = (specVal.Version * 4) + 17;

        var isFunc = new bool[size, size];
        var baseModules = new bool[size, size];
        PlaceFunctionPatterns(baseModules, isFunc, specVal);

        // Place data bits in zigzag
        var bitIdx = 0;
        var totalBits = codewords.Length * 8;
        var dir = -1;
        for (var col = size - 1; col >= 1; col -= 2)
        {
            if (col == 6) col--;
            for (var step = 0; step < size; step++)
            {
                var r = dir == -1 ? (size - 1 - step) : step;
                for (var dc = 0; dc < 2; dc++)
                {
                    var c = col - dc;
                    if (isFunc[r, c])
                    {
                        continue;
                    }

                    var dark = false;
                    if (bitIdx < totalBits)
                    {
                        var b = codewords[bitIdx >> 3];
                        dark = ((b >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }

                    baseModules[r, c] = dark;
                }
            }

            dir = -dir;
        }

        // Select mask 0..7 with lowest ISO 18004 penalty
        bool[,]? bestMatrix = null;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseModules.Clone();
            ApplyMaskAndFormat(candidate, isFunc, size, mask);
            var penalty = ComputePenalty(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMatrix = candidate;
            }
        }

        return bestMatrix!;
    }

    /// <summary>Converts a QR module matrix into a crisp single-path SVG/Avalonia PathGeometry string (in module units).</summary>
    public static string ToPathGeometryData(bool[,] modules, int quietZone = 2)
    {
        var size = modules.GetLength(0);
        var sb = new StringBuilder(size * size * 10);
        for (var r = 0; r < size; r++)
        {
            var c = 0;
            while (c < size)
            {
                if (!modules[r, c])
                {
                    c++;
                    continue;
                }

                var start = c;
                while (c < size && modules[r, c]) c++;
                var width = c - start;
                sb.Append($"M{start + quietZone},{r + quietZone}h{width}v1h-{width}z");
            }
        }

        return sb.ToString();
    }

    private static byte[] BuildDataAndEcCodewords(byte[] payload, VersionSpec spec)
    {
        var data = new byte[spec.DataCodewords];
        var bitPos = 0;

        void WriteBits(int value, int count)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                if (((value >> i) & 1) != 0)
                {
                    data[bitPos >> 3] |= (byte)(1 << (7 - (bitPos & 7)));
                }

                bitPos++;
            }
        }

        WriteBits(0b0100, 4); // Byte mode
        WriteBits(payload.Length, 8);
        foreach (var b in payload)
        {
            WriteBits(b, 8);
        }

        var rem = (spec.DataCodewords * 8) - bitPos;
        WriteBits(0, Math.Min(4, rem));
        while ((bitPos & 7) != 0)
        {
            WriteBits(0, 1);
        }

        var bytePos = bitPos >> 3;
        var padAlt = false;
        while (bytePos < spec.DataCodewords)
        {
            data[bytePos++] = padAlt ? (byte)0x11 : (byte)0xEC;
            padAlt = !padAlt;
        }

        var dataPerBlock = spec.DataCodewords / spec.Blocks;
        var gen = BuildRsGenerator(spec.EcPerBlock);
        var dataBlocks = new byte[spec.Blocks][];
        var ecBlocks = new byte[spec.Blocks][];

        for (var b = 0; b < spec.Blocks; b++)
        {
            dataBlocks[b] = new byte[dataPerBlock];
            Array.Copy(data, b * dataPerBlock, dataBlocks[b], 0, dataPerBlock);
            ecBlocks[b] = ComputeRsRemainder(dataBlocks[b], gen);
        }

        var output = new byte[spec.DataCodewords + (spec.Blocks * spec.EcPerBlock)];
        var idx = 0;
        for (var i = 0; i < dataPerBlock; i++)
        {
            for (var b = 0; b < spec.Blocks; b++) output[idx++] = dataBlocks[b][i];
        }

        for (var i = 0; i < spec.EcPerBlock; i++)
        {
            for (var b = 0; b < spec.Blocks; b++) output[idx++] = ecBlocks[b][i];
        }

        return output;
    }

    private static byte[] BuildRsGenerator(int degree)
    {
        var gen = new byte[degree];
        gen[degree - 1] = 1;
        var root = (byte)1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                var prod = GfMul(gen[j], root);
                if (j + 1 < degree)
                {
                    gen[j] = (byte)(prod ^ gen[j + 1]);
                }
                else
                {
                    gen[j] = prod;
                }
            }

            root = GfMul(root, 0x02);
        }

        return gen;
    }

    private static byte[] ComputeRsRemainder(byte[] data, byte[] gen)
    {
        var rem = new byte[gen.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, rem.Length - 1);
            rem[^1] = 0;
            for (var i = 0; i < gen.Length; i++)
            {
                rem[i] ^= GfMul(gen[i], factor);
            }
        }

        return rem;
    }

    private static byte GfMul(byte x, byte y) =>
        (x == 0 || y == 0) ? (byte)0 : GfExp[GfLog[x] + GfLog[y]];

    private static void PlaceFunctionPatterns(bool[,] modules, bool[,] isFunc, VersionSpec spec)
    {
        var size = modules.GetLength(0);

        void SetFunc(int r, int c, bool dark)
        {
            if (r >= 0 && r < size && c >= 0 && c < size)
            {
                modules[r, c] = dark;
                isFunc[r, c] = true;
            }
        }

        void DrawFinder(int top, int left)
        {
            for (var dr = -1; dr <= 7; dr++)
            {
                for (var dc = -1; dc <= 7; dc++)
                {
                    var dist = Math.Max(Math.Abs(dr - 3), Math.Abs(dc - 3));
                    var dark = dist != 2 && dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6;
                    SetFunc(top + dr, left + dc, dark);
                }
            }
        }

        DrawFinder(0, 0);
        DrawFinder(0, size - 7);
        DrawFinder(size - 7, 0);

        // Alignment patterns
        foreach (var cr in spec.AlignCenters)
        {
            foreach (var cc in spec.AlignCenters)
            {
                if ((cr <= 8 && cc <= 8) || (cr <= 8 && cc >= size - 8) || (cr >= size - 8 && cc <= 8))
                {
                    continue;
                }

                for (var dr = -2; dr <= 2; dr++)
                {
                    for (var dc = -2; dc <= 2; dc++)
                    {
                        var dark = Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1;
                        SetFunc(cr + dr, cc + dc, dark);
                    }
                }
            }
        }

        // Timing patterns
        for (var i = 8; i < size - 8; i++)
        {
            SetFunc(6, i, (i & 1) == 0);
            SetFunc(i, 6, (i & 1) == 0);
        }

        // Fixed dark module + format strips reservation
        SetFunc(size - 8, 8, true);
        for (var i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                isFunc[8, i] = true;
                isFunc[i, 8] = true;
            }
        }

        for (var i = 0; i < 8; i++)
        {
            isFunc[8, size - 1 - i] = true;
        }

        for (var i = 0; i < 7; i++)
        {
            isFunc[size - 1 - i, 8] = true;
        }
    }

    private static void ApplyMaskAndFormat(bool[,] modules, bool[,] isFunc, int size, int mask)
    {
        for (var r = 0; r < size; r++)
        {
            for (var c = 0; c < size; c++)
            {
                if (isFunc[r, c]) continue;
                var invert = mask switch
                {
                    0 => ((r + c) & 1) == 0,
                    1 => (r & 1) == 0,
                    2 => (c % 3) == 0,
                    3 => ((r + c) % 3) == 0,
                    4 => (((r >> 1) + (c / 3)) & 1) == 0,
                    5 => ((r * c) & 1) + ((r * c) % 3) == 0,
                    6 => ((((r * c) & 1) + ((r * c) % 3)) & 1) == 0,
                    7 => ((((r + c) & 1) + ((r * c) % 3)) & 1) == 0,
                    _ => false,
                };
                if (invert) modules[r, c] = !modules[r, c];
            }
        }

        // BCH(15, 5) format bits for ECC Level M (00) + 3-bit mask
        var data = mask; // (00 << 3) | mask
        var rem = data;
        for (var i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        }

        var format = ((data << 10) | rem) ^ 0x5412;

        // Top-left strip: bits 14..9 on row 8 cols 0..5; bit 8 at (8,7); bit 7 at (8,8); bit 6 at (7,8); bits 5..0 on col 8 rows 5..0
        for (var i = 0; i < 6; i++) modules[8, i] = ((format >> (14 - i)) & 1) != 0;
        modules[8, 7] = ((format >> 8) & 1) != 0;
        modules[8, 8] = ((format >> 7) & 1) != 0;
        modules[7, 8] = ((format >> 6) & 1) != 0;
        for (var i = 0; i < 6; i++) modules[i, 8] = ((format >> i) & 1) != 0;

        // Second copy: bottom-left col 8 (size-1..size-7 = bits 14..8) & top-right row 8 (size-8..size-1 = bits 7..0)
        for (var i = 0; i < 7; i++) modules[size - 1 - i, 8] = ((format >> (14 - i)) & 1) != 0;
        for (var i = 0; i < 8; i++) modules[8, size - 8 + i] = ((format >> (7 - i)) & 1) != 0;
    }

    private static int ComputePenalty(bool[,] m, int size)
    {
        var penalty = 0;
        for (var r = 0; r < size; r++)
        {
            var runH = 1;
            var runV = 1;
            for (var i = 1; i < size; i++)
            {
                if (m[r, i] == m[r, i - 1]) runH++;
                else { if (runH >= 5) penalty += runH - 2; runH = 1; }

                if (m[i, r] == m[i - 1, r]) runV++;
                else { if (runV >= 5) penalty += runV - 2; runV = 1; }
            }

            if (runH >= 5) penalty += runH - 2;
            if (runV >= 5) penalty += runV - 2;
        }

        for (var r = 0; r < size - 1; r++)
        {
            for (var c = 0; c < size - 1; c++)
            {
                var v = m[r, c];
                if (m[r, c + 1] == v && m[r + 1, c] == v && m[r + 1, c + 1] == v) penalty += 3;
            }
        }

        return penalty;
    }
}
