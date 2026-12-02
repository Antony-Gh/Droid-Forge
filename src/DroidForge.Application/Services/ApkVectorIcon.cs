using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET representation of an Android <c>&lt;vector&gt;</c> or <c>&lt;adaptive-icon&gt;</c>
/// launcher drawable extracted from an APK, serialized with a <c>DFV1</c> magic header so it can
/// be cached alongside raster PNG/WebP/JPEG bytes and rendered natively by the UI layer.
/// </summary>
public sealed record ApkVectorIcon
{
    public float ViewportWidth { get; init; } = 108f;

    public float ViewportHeight { get; init; } = 108f;

    /// <summary>
    /// When true, the icon follows the Android 108×108 adaptive-icon specification where the visible
    /// home-screen safe zone is the center 72×72 region (inset 18dp on each edge).
    /// </summary>
    public bool IsAdaptiveIcon { get; init; }

    /// <summary>Optional solid background ARGB color (e.g., <c>0xFFFFFFFF</c>) for adaptive icons.</summary>
    public uint? BackgroundColorArgb { get; init; }

    /// <summary>Optional background gradient (e.g., from a <c>&lt;shape&gt;&lt;gradient&gt;</c> drawable).</summary>
    public ApkVectorGradient? BackgroundGradient { get; init; }

    /// <summary>Ordered vector layers rendered bottom-to-top (background layer first, then foreground).</summary>
    public IReadOnlyList<ApkVectorLayer> Layers { get; init; } = [];
}

public sealed record ApkVectorLayer
{
    public float ViewportWidth { get; init; } = 108f;

    public float ViewportHeight { get; init; } = 108f;

    /// <summary>Optional inset fraction applied around this layer (e.g. from <c>&lt;inset&gt;</c>).</summary>
    public float InsetLeft { get; init; }

    public float InsetTop { get; init; }

    public float InsetRight { get; init; }

    public float InsetBottom { get; init; }

    /// <summary>Optional solid fill color for simple shape/color layers.</summary>
    public uint? SolidColorArgb { get; init; }

    /// <summary>Optional embedded raster PNG/WebP/JPEG bytes (e.g. an adaptive-icon bitmap layer).</summary>
    public byte[]? RasterBytes { get; init; }

    public ApkVectorGroup Root { get; init; } = new();
}

public sealed record ApkVectorGroup
{
    public float TranslateX { get; init; }

    public float TranslateY { get; init; }

    public float ScaleX { get; init; } = 1f;

    public float ScaleY { get; init; } = 1f;

    public float Rotation { get; init; }

    public float PivotX { get; init; }

    public float PivotY { get; init; }

    public IReadOnlyList<string> ClipPaths { get; init; } = [];

    public IReadOnlyList<ApkVectorPath> Paths { get; init; } = [];

    public IReadOnlyList<ApkVectorGroup> Children { get; init; } = [];
}

public sealed record ApkVectorPath
{
    public required string PathData { get; init; }

    public uint? FillColorArgb { get; init; }

    public ApkVectorGradient? FillGradient { get; init; }

    public float FillAlpha { get; init; } = 1f;

    public uint? StrokeColorArgb { get; init; }

    public ApkVectorGradient? StrokeGradient { get; init; }

    public float StrokeWidth { get; init; }

    public float StrokeAlpha { get; init; } = 1f;

    public bool FillRuleEvenOdd { get; init; }

    /// <summary>0 = butt, 1 = round, 2 = square.</summary>
    public int StrokeLineCap { get; init; }

    /// <summary>0 = miter, 1 = round, 2 = bevel.</summary>
    public int StrokeLineJoin { get; init; }
}

public sealed record ApkVectorGradient
{
    /// <summary>0 = linear, 1 = radial, 2 = sweep (approximated as radial/linear).</summary>
    public int GradientType { get; init; }

    public float StartX { get; init; }

    public float StartY { get; init; }

    public float EndX { get; init; }

    public float EndY { get; init; }

    public float CenterX { get; init; }

    public float CenterY { get; init; }

    public float Radius { get; init; }

    /// <summary>Angle in degrees for shape gradients when explicit start/end points are absent.</summary>
    public float? AngleDegrees { get; init; }

    public IReadOnlyList<ApkVectorGradientStop> Stops { get; init; } = [];
}

public sealed record ApkVectorGradientStop(float Offset, uint ColorArgb);

/// <summary>
/// Binary framing codec (<c>DFV1</c> + UTF-8 JSON) for <see cref="ApkVectorIcon"/> payloads.
/// </summary>
public static class ApkVectorIconCodec
{
    private static readonly byte[] MagicHeader = "DFV1"u8.ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static bool IsVectorPayload(ReadOnlySpan<byte> bytes) =>
        bytes.Length > MagicHeader.Length
        && bytes[0] == MagicHeader[0]
        && bytes[1] == MagicHeader[1]
        && bytes[2] == MagicHeader[2]
        && bytes[3] == MagicHeader[3];

    public static byte[] Encode(ApkVectorIcon icon)
    {
        ArgumentNullException.ThrowIfNull(icon);
        var json = JsonSerializer.SerializeToUtf8Bytes(icon, JsonOptions);
        var payload = new byte[MagicHeader.Length + json.Length];
        MagicHeader.CopyTo(payload, 0);
        json.CopyTo(payload, MagicHeader.Length);
        return payload;
    }

    public static ApkVectorIcon? Decode(ReadOnlySpan<byte> bytes)
    {
        if (!IsVectorPayload(bytes))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ApkVectorIcon>(bytes[MagicHeader.Length..], JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
