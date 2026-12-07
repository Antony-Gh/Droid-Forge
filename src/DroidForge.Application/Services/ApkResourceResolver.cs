using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET binary AndroidManifest.xml (AXML) and resources.arsc (ARSC) parser.
/// Resolves exact launcher icon paths (including R8/DexGuard-obfuscated extensionless
/// <c>res/raw/xx</c> entries, ARSC resource aliases, compact entries, and
/// <c>&lt;adaptive-icon&gt;</c> / <c>&lt;vector&gt;</c> drawables) and human-readable
/// application labels directly from an APK <see cref="ZipArchive"/> without external tools.
/// </summary>
public static class ApkResourceResolver
{
    private const ushort ChunkStringPool = 0x0001;
    private const ushort ChunkTable = 0x0002;
    private const ushort ChunkXml = 0x0003;
    private const ushort ChunkXmlResourceMap = 0x0180;
    private const ushort ChunkXmlStartElement = 0x0102;
    private const ushort ChunkXmlEndElement = 0x0103;
    private const ushort ChunkTablePackage = 0x0200;
    private const ushort ChunkTableType = 0x0201;
    private const ushort ChunkTableTypeSpec = 0x0202;

    // Android framework attribute resource IDs (android:*)
    private const uint AttrLabel = 0x01010001;
    private const uint AttrIcon = 0x01010002;
    private const uint AttrSrc = 0x01010119;
    private const uint AttrTint = 0x01010121;
    private const uint AttrHeight = 0x01010155;
    private const uint AttrWidth = 0x01010159;
    private const uint AttrDrawable = 0x01010199;
    private const uint AttrStartColor = 0x0101019d;
    private const uint AttrEndColor = 0x0101019e;
    private const uint AttrAngle = 0x010101a0;
    private const uint AttrType = 0x010101a1;
    private const uint AttrCenterX = 0x010101a2;
    private const uint AttrCenterY = 0x010101a3;
    private const uint AttrGradientRadius = 0x010101a4;
    private const uint AttrColor = 0x010101a5;
    private const uint AttrPivotX = 0x010101b5;
    private const uint AttrPivotY = 0x010101b6;
    private const uint AttrInsetLeft = 0x010101b7;
    private const uint AttrInsetRight = 0x010101b8;
    private const uint AttrInsetTop = 0x010101b9;
    private const uint AttrInsetBottom = 0x010101ba;
    private const uint AttrCenterColor = 0x0101020b;
    private const uint AttrScaleX = 0x01010324;
    private const uint AttrScaleY = 0x01010325;
    private const uint AttrRotation = 0x01010326;
    private const uint AttrViewportWidth = 0x01010402;
    private const uint AttrViewportHeight = 0x01010403;
    private const uint AttrFillColor = 0x01010404;
    private const uint AttrPathData = 0x01010405;
    private const uint AttrStrokeColor = 0x01010406;
    private const uint AttrStrokeWidth = 0x01010407;
    private const uint AttrStrokeLineCap = 0x0101040b;
    private const uint AttrStrokeLineJoin = 0x0101040c;
    private const uint AttrInset = 0x01010443;
    private const uint AttrTranslateX = 0x01010457;
    private const uint AttrTranslateY = 0x01010458;
    private const uint AttrStrokeAlpha = 0x010104cb;
    private const uint AttrFillAlpha = 0x010104cc;
    private const uint AttrStartX = 0x01010510;
    private const uint AttrStartY = 0x01010511;
    private const uint AttrEndX = 0x01010512;
    private const uint AttrEndY = 0x01010513;
    private const uint AttrOffset = 0x01010514;
    private const uint AttrName = 0x01010003;
    private const uint AttrDebuggable = 0x0101000f;
    private const uint AttrMinSdkVersion = 0x0101020c;
    private const uint AttrVersionCode = 0x0101021b;
    private const uint AttrVersionName = 0x0101021c;
    private const uint AttrTargetSdkVersion = 0x01010270;
    private const uint AttrTestOnly = 0x01010272;
    private const uint AttrFillType = 0x0101051e;
    private const uint AttrRoundIcon = 0x0101052c;

    // Res_value data types
    private const byte TypeReference = 0x01;
    private const byte TypeString = 0x03;
    private const byte TypeFloat = 0x04;
    private const byte TypeDimension = 0x05;
    private const byte TypeFraction = 0x06;
    private const byte TypeIntDec = 0x10;
    private const byte TypeIntHex = 0x11;
    private const byte TypeIntBoolean = 0x12;
    private const byte TypeIntColorArgb8 = 0x1c;
    private const byte TypeIntColorRgb8 = 0x1d;
    private const byte TypeIntColorArgb4 = 0x1e;
    private const byte TypeIntColorRgb4 = 0x1f;

    private const ushort EntryFlagComplex = 0x0001;
    private const ushort EntryFlagCompact = 0x0008;

    private static readonly float[] ComplexRadixMults =
    [
        1.0f / (1 << 8),
        1.0f / (1 << 15),
        1.0f / (1 << 23),
        1.0f / (1 << 31),
    ];

    public sealed record ApkMetadata(byte[]? IconBytes, string? AppLabel, IReadOnlyList<string> CandidateIconPaths);

    internal sealed record ApkManifestDetails(
        string? PackageName,
        string? VersionName,
        long? VersionCode,
        int? MinSdk,
        int? TargetSdk,
        bool IsDebuggable,
        bool IsTestOnly,
        IReadOnlyList<string> RequestedPermissions);

    internal static (ApkMetadata Visual, ApkManifestDetails Manifest) ExtractFullInspection(ZipArchive zip)
    {
        var manifestEntry = zip.GetEntry("AndroidManifest.xml");
        var arscEntry = zip.GetEntry("resources.arsc");
        var table = arscEntry is not null ? ParseResourceTable(arscEntry) : null;

        var visual = ExtractIconAndLabel(zip);
        var manifest = manifestEntry is not null
            ? ParseManifestInspection(manifestEntry, table)
            : new ApkManifestDetails(null, null, null, null, null, false, false, []);
        return (visual, manifest);
    }

    private static ApkManifestDetails ParseManifestInspection(ZipArchiveEntry manifestEntry, ResourceTable? table)
    {
        try
        {
            var data = ReadEntryBytesBounded(manifestEntry, 16 * 1024 * 1024);
            if (data is null)
            {
                return new ApkManifestDetails(null, null, null, null, null, false, false, []);
            }

            var doc = ParseAxmlDocument(data);
            if (doc is null || !string.Equals(doc.Root.TagName, "manifest", StringComparison.OrdinalIgnoreCase))
            {
                return new ApkManifestDetails(null, null, null, null, null, false, false, []);
            }

            var pkgAttr = doc.Root.FindAttribute(0u, "package");
            var pkgName = pkgAttr is { } pk && !string.IsNullOrWhiteSpace(pk.StringValue) ? pk.StringValue.Trim() : null;

            var versionName = ResolveStringOrRefAttr(doc.Root.FindAttribute(AttrVersionName, "versionName"), table);
            var versionCode = ReadIntOrLongAttr(doc.Root.FindAttribute(AttrVersionCode, "versionCode"));

            int? minSdk = null;
            int? targetSdk = null;
            var isDebuggable = false;
            var isTestOnly = false;
            var perms = new HashSet<string>(StringComparer.Ordinal);

            foreach (var child in doc.Root.Children)
            {
                if (string.Equals(child.TagName, "uses-sdk", StringComparison.OrdinalIgnoreCase))
                {
                    minSdk ??= (int?)ReadIntOrLongAttr(child.FindAttribute(AttrMinSdkVersion, "minSdkVersion"));
                    targetSdk ??= (int?)ReadIntOrLongAttr(child.FindAttribute(AttrTargetSdkVersion, "targetSdkVersion"));
                }
                else if (string.Equals(child.TagName, "uses-permission", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(child.TagName, "uses-permission-sdk-23", StringComparison.OrdinalIgnoreCase))
                {
                    var permName = ResolveStringOrRefAttr(child.FindAttribute(AttrName, "name"), table);
                    if (!string.IsNullOrWhiteSpace(permName))
                    {
                        perms.Add(permName.Trim());
                    }
                }
                else if (string.Equals(child.TagName, "application", StringComparison.OrdinalIgnoreCase))
                {
                    if (child.FindAttribute(AttrDebuggable, "debuggable") is { } dbg
                        && (dbg.DataType == TypeIntBoolean || dbg.DataType == TypeIntDec || dbg.DataType == TypeIntHex))
                    {
                        isDebuggable = dbg.Data != 0;
                    }

                    if (child.FindAttribute(AttrTestOnly, "testOnly") is { } testOnly
                        && (testOnly.DataType == TypeIntBoolean || testOnly.DataType == TypeIntDec || testOnly.DataType == TypeIntHex))
                    {
                        isTestOnly = testOnly.Data != 0;
                    }
                }
            }

            return new ApkManifestDetails(
                pkgName,
                versionName,
                versionCode,
                minSdk,
                targetSdk,
                isDebuggable,
                isTestOnly,
                perms.OrderBy(p => p, StringComparer.Ordinal).ToArray());
        }
        catch
        {
            return new ApkManifestDetails(null, null, null, null, null, false, false, []);
        }
    }

    private static string? ResolveStringOrRefAttr(AxmlAttribute? attr, ResourceTable? table)
    {
        if (attr is not { } a)
        {
            return null;
        }

        if (a.DataType == TypeReference && a.Data != 0 && table is not null)
        {
            return table.ResolveBestString(a.Data);
        }

        return string.IsNullOrWhiteSpace(a.StringValue) ? null : a.StringValue.Trim();
    }

    private static long? ReadIntOrLongAttr(AxmlAttribute? attr)
    {
        if (attr is not { } a)
        {
            return null;
        }

        if (a.DataType == TypeIntDec || a.DataType == TypeIntHex)
        {
            return unchecked((int)a.Data);
        }

        if (!string.IsNullOrWhiteSpace(a.StringValue) && long.TryParse(a.StringValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static byte[]? ReadEntryBytesBounded(ZipArchiveEntry entry, int maxBytes)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        var total = 0;
        while (true)
        {
            var toRead = Math.Min(buf.Length, (maxBytes - total) + 1);
            var n = s.Read(buf, 0, toRead);
            if (n <= 0)
            {
                break;
            }

            if (total + n > maxBytes)
            {
                return null;
            }

            ms.Write(buf, 0, n);
            total += n;
        }

        return ms.ToArray();
    }

    public static ApkMetadata ExtractIconAndLabel(Stream apkStream)
    {
        try
        {
            using var zip = new ZipArchive(apkStream, ZipArchiveMode.Read, leaveOpen: true);
            return ExtractIconAndLabel(zip);
        }
        catch
        {
            return new ApkMetadata(null, null, []);
        }
    }

    public static ApkMetadata ExtractIconAndLabel(ZipArchive zip)
    {
        var manifestEntry = zip.GetEntry("AndroidManifest.xml");
        var arscEntry = zip.GetEntry("resources.arsc");

        var manifestInfo = manifestEntry is not null ? ParseManifestApplication(manifestEntry) : default;
        var table = arscEntry is not null ? ParseResourceTable(arscEntry) : null;

        // 1. Resolve human-readable application label
        string? label = manifestInfo.LiteralLabel;
        if (string.IsNullOrWhiteSpace(label) && manifestInfo.LabelResId != 0 && table is not null)
        {
            label = table.ResolveBestString(manifestInfo.LabelResId);
        }

        // 2. Resolve exact icon path(s) via AndroidManifest -> resources.arsc (following aliases + adaptive-icon XML)
        var candidatePaths = new List<string>();
        byte[]? iconBytes = null;
        byte[]? vectorBytes = null;

        if (table is not null)
        {
            var iconIds = new List<uint>(2);
            if (manifestInfo.RoundIconResId != 0) iconIds.Add(manifestInfo.RoundIconResId);
            if (manifestInfo.IconResId != 0 && manifestInfo.IconResId != manifestInfo.RoundIconResId) iconIds.Add(manifestInfo.IconResId);

            foreach (var resId in iconIds)
            {
                var visited = new HashSet<uint>();
                var paths = ResolveDrawablePathsRecursive(zip, table, resId, depth: 0, visited);
                foreach (var p in paths)
                {
                    if (!candidatePaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                    {
                        candidatePaths.Add(p);
                    }
                }

                iconBytes ??= ReadBestRasterFromZip(zip, paths);
                if (iconBytes is not null)
                {
                    break;
                }

                // If no raster exists for this resId, try parsing a full <adaptive-icon> / <vector> drawable.
                if (vectorBytes is null)
                {
                    var vectorIcon = TryResolveVectorOrAdaptiveIcon(zip, table, resId, depth: 0, new HashSet<uint>());
                    if (vectorIcon is not null && HasRenderableContent(vectorIcon))
                    {
                        vectorBytes = ApkVectorIconCodec.Encode(vectorIcon);
                    }
                }
            }
        }

        // Prefer manifest-declared raster, then manifest-declared adaptive/vector icon, then heuristic raster scan.
        iconBytes ??= vectorBytes ?? HeuristicScanRasterIcon(zip);

        return new ApkMetadata(iconBytes, string.IsNullOrWhiteSpace(label) ? null : label.Trim(), candidatePaths);
    }

    public static byte[]? ReadFirstRasterFromZip(ZipArchive zip, IEnumerable<string> paths) =>
        ReadBestRasterFromZip(zip, paths);

    public static byte[]? ReadBestRasterFromZip(ZipArchive zip, IEnumerable<string> paths)
    {
        byte[]? bestExtensionless = null;
        var sawDensityOrderedRaster = false;

        foreach (var path in paths)
        {
            var entry = zip.GetEntry(path);
            if (entry is null || entry.Length <= 0 || entry.Length > 4 * 1024 * 1024)
            {
                continue;
            }

            if (IsRasterImagePath(path))
            {
                // Paths with raster extensions are already ordered highest-density first by ARSC.
                return ReadEntryBytes(entry);
            }

            // Extensionless obfuscated resource (e.g. DexGuard res/raw/aeu): verify raster magic bytes.
            var bytes = ReadEntryBytes(entry);
            if (HasRasterMagicBytes(bytes))
            {
                // When density metadata is absent (all density == 0), pick the highest-resolution (largest) raster
                // up to 512 KiB instead of returning a tiny mdpi thumbnail first.
                if (!sawDensityOrderedRaster && bestExtensionless is not null)
                {
                    if (bytes.Length > bestExtensionless.Length && bytes.Length <= 512 * 1024)
                    {
                        bestExtensionless = bytes;
                    }
                }
                else
                {
                    bestExtensionless = bytes;
                }
            }
        }

        return bestExtensionless;
    }

    private static List<string> ResolveDrawablePathsRecursive(
        ZipArchive zip,
        ResourceTable table,
        uint resId,
        int depth,
        HashSet<uint> visited)
    {
        var result = new List<string>();
        if (depth > 5 || resId == 0 || !visited.Add(resId))
        {
            return result;
        }

        var candidates = table.ResolveAllStringsByDensity(resId);
        foreach (var path in candidates)
        {
            if (IsRasterImagePath(path))
            {
                result.Add(path);
                continue;
            }

            var entry = zip.GetEntry(path);
            if (entry is not null && entry.Length > 0 && entry.Length <= 4 * 1024 * 1024)
            {
                var header = PeekEntryHeader(entry, 16);
                if (HasRasterMagicBytes(header))
                {
                    result.Add(path);
                    continue;
                }

                if ((path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || IsBinaryAxmlHeader(header))
                    && entry.Length <= 256 * 1024)
                {
                    var nestedIds = ParseDrawableReferencesFromXml(entry);
                    foreach (var nestedId in nestedIds)
                    {
                        result.AddRange(ResolveDrawablePathsRecursive(zip, table, nestedId, depth + 1, visited));
                    }

                    continue;
                }
            }
            else if (!path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                // Entry may live inside a density split APK (e.g. split_config.xxhdpi.apk).
                result.Add(path);
            }
        }

        return result;
    }

    private static ApkVectorIcon? TryResolveVectorOrAdaptiveIcon(
        ZipArchive zip,
        ResourceTable table,
        uint resId,
        int depth,
        HashSet<uint> visited)
    {
        if (depth > 5 || resId == 0 || !visited.Add(resId))
        {
            return null;
        }

        var candidates = table.ResolveAllStringsByDensity(resId);
        foreach (var path in candidates)
        {
            var entry = zip.GetEntry(path);
            if (entry is null || entry.Length <= 0 || entry.Length > 256 * 1024)
            {
                continue;
            }

            var data = ReadEntryBytes(entry);
            if (!IsBinaryAxmlHeader(data))
            {
                continue;
            }

            var doc = ParseAxmlDocument(data);
            if (doc is null)
            {
                continue;
            }

            var rootTag = doc.Root.TagName;
            if (string.Equals(rootTag, "adaptive-icon", StringComparison.OrdinalIgnoreCase))
            {
                return BuildAdaptiveIcon(zip, table, doc.Root, depth + 1);
            }

            if (string.Equals(rootTag, "vector", StringComparison.OrdinalIgnoreCase))
            {
                var layer = BuildVectorLayer(zip, table, doc.Root);
                if (layer is not null)
                {
                    return new ApkVectorIcon
                    {
                        ViewportWidth = layer.ViewportWidth,
                        ViewportHeight = layer.ViewportHeight,
                        IsAdaptiveIcon = false,
                        Layers = [layer],
                    };
                }
            }

            if (string.Equals(rootTag, "inset", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rootTag, "layer-list", StringComparison.OrdinalIgnoreCase))
            {
                var layers = BuildDrawableLayersFromElement(zip, table, doc.Root, depth + 1);
                if (layers.Count > 0)
                {
                    return new ApkVectorIcon
                    {
                        ViewportWidth = layers[0].ViewportWidth,
                        ViewportHeight = layers[0].ViewportHeight,
                        IsAdaptiveIcon = false,
                        Layers = layers,
                    };
                }
            }
        }

        return null;
    }

    private static ApkVectorIcon? BuildAdaptiveIcon(
        ZipArchive zip,
        ResourceTable table,
        AxmlNode adaptiveRoot,
        int depth)
    {
        uint? bgColor = null;
        ApkVectorGradient? bgGradient = null;
        var layers = new List<ApkVectorLayer>();

        foreach (var child in adaptiveRoot.Children)
        {
            var isBackground = string.Equals(child.TagName, "background", StringComparison.OrdinalIgnoreCase);
            var isForeground = string.Equals(child.TagName, "foreground", StringComparison.OrdinalIgnoreCase);
            if (!isBackground && !isForeground)
            {
                continue;
            }

            var drawableAttr = child.FindAttribute(AttrDrawable, "drawable");
            if (drawableAttr is { } attr)
            {
                if (TryExtractInlineColor(attr, out var inlineColor))
                {
                    if (isBackground) bgColor = inlineColor;
                    else layers.Add(new ApkVectorLayer { SolidColorArgb = inlineColor });
                    continue;
                }

                if (attr.DataType == TypeReference && attr.Data != 0)
                {
                    var resolvedLayers = ResolveDrawableLayersById(zip, table, attr.Data, depth + 1, new HashSet<uint>(), out var resolvedColor, out var resolvedGradient);
                    if (isBackground)
                    {
                        if (resolvedColor is not null && resolvedLayers.Count == 0)
                        {
                            bgColor = resolvedColor;
                        }
                        else if (resolvedGradient is not null && resolvedLayers.Count == 0)
                        {
                            bgGradient = resolvedGradient;
                        }
                        else
                        {
                            layers.AddRange(resolvedLayers);
                        }
                    }
                    else
                    {
                        layers.AddRange(resolvedLayers);
                    }

                    continue;
                }
            }

            // Inline child drawable inside <background> or <foreground> (e.g. <bitmap>, <inset>, <shape>, <vector>, <color>)
            foreach (var nested in child.Children)
            {
                if (string.Equals(nested.TagName, "color", StringComparison.OrdinalIgnoreCase))
                {
                    var c = ResolveColorAttr(nested.FindAttribute(AttrColor, "color"), table);
                    if (c is not null)
                    {
                        if (isBackground) bgColor = c;
                        else layers.Add(new ApkVectorLayer { SolidColorArgb = c });
                    }
                }
                else
                {
                    layers.AddRange(BuildDrawableLayersFromElement(zip, table, nested, depth + 1));
                }
            }
        }

        if (layers.Count == 0 && bgColor is null && bgGradient is null)
        {
            return null;
        }

        return new ApkVectorIcon
        {
            ViewportWidth = 108f,
            ViewportHeight = 108f,
            IsAdaptiveIcon = true,
            BackgroundColorArgb = bgColor,
            BackgroundGradient = bgGradient,
            Layers = layers,
        };
    }

    private static List<ApkVectorLayer> ResolveDrawableLayersById(
        ZipArchive zip,
        ResourceTable table,
        uint resId,
        int depth,
        HashSet<uint> visited,
        out uint? solidColor,
        out ApkVectorGradient? shapeGradient)
    {
        solidColor = null;
        shapeGradient = null;
        var layers = new List<ApkVectorLayer>();
        if (depth > 6 || resId == 0 || !visited.Add(resId))
        {
            return layers;
        }

        // 1. Direct color resource (@color/...)
        var color = table.ResolveColor(resId);
        if (color is not null)
        {
            solidColor = color;
            return layers;
        }

        // 2. String file path(s) in resources.arsc
        var candidates = table.ResolveAllStringsByDensity(resId);
        foreach (var path in candidates)
        {
            var entry = zip.GetEntry(path);
            if (entry is null || entry.Length <= 0 || entry.Length > 2 * 1024 * 1024)
            {
                continue;
            }

            var bytes = ReadEntryBytes(entry);
            if (IsRasterImagePath(path) || HasRasterMagicBytes(bytes))
            {
                layers.Add(new ApkVectorLayer { RasterBytes = bytes });
                return layers;
            }

            if (IsBinaryAxmlHeader(bytes))
            {
                var doc = ParseAxmlDocument(bytes);
                if (doc is null)
                {
                    continue;
                }

                if (string.Equals(doc.Root.TagName, "shape", StringComparison.OrdinalIgnoreCase))
                {
                    var shapeGrad = TryExtractShapeGradient(doc.Root, table);
                    if (shapeGrad is not null)
                    {
                        shapeGradient = shapeGrad;
                        return layers;
                    }

                    var shapeColor = TryExtractShapeSolidColor(doc.Root, table);
                    if (shapeColor is not null)
                    {
                        solidColor = shapeColor;
                        return layers;
                    }
                }

                var parsed = BuildDrawableLayersFromElement(zip, table, doc.Root, depth + 1);
                if (parsed.Count > 0)
                {
                    layers.AddRange(parsed);
                    return layers;
                }
            }
        }

        return layers;
    }

    private static List<ApkVectorLayer> BuildDrawableLayersFromElement(
        ZipArchive zip,
        ResourceTable table,
        AxmlNode node,
        int depth)
    {
        var layers = new List<ApkVectorLayer>();
        if (depth > 6)
        {
            return layers;
        }

        if (string.Equals(node.TagName, "vector", StringComparison.OrdinalIgnoreCase))
        {
            var layer = BuildVectorLayer(zip, table, node);
            if (layer is not null)
            {
                layers.Add(layer);
            }

            return layers;
        }

        if (string.Equals(node.TagName, "inset", StringComparison.OrdinalIgnoreCase))
        {
            var uniform = ReadFractionOrRatio(node.FindAttribute(AttrInset, "inset"), 108f);
            var left = ReadFractionOrRatio(node.FindAttribute(AttrInsetLeft, "insetLeft"), 108f) ?? uniform ?? 0f;
            var top = ReadFractionOrRatio(node.FindAttribute(AttrInsetTop, "insetTop"), 108f) ?? uniform ?? 0f;
            var right = ReadFractionOrRatio(node.FindAttribute(AttrInsetRight, "insetRight"), 108f) ?? uniform ?? 0f;
            var bottom = ReadFractionOrRatio(node.FindAttribute(AttrInsetBottom, "insetBottom"), 108f) ?? uniform ?? 0f;

            var inner = new List<ApkVectorLayer>();
            var drawableAttr = node.FindAttribute(AttrDrawable, "drawable");
            if (drawableAttr is { DataType: TypeReference, Data: not 0 } dInset)
            {
                inner.AddRange(ResolveDrawableLayersById(zip, table, dInset.Data, depth + 1, new HashSet<uint>(), out var sc, out _));
                if (inner.Count == 0 && sc is not null)
                {
                    inner.Add(new ApkVectorLayer { SolidColorArgb = sc });
                }
            }
            else
            {
                foreach (var child in node.Children)
                {
                    inner.AddRange(BuildDrawableLayersFromElement(zip, table, child, depth + 1));
                }
            }

            foreach (var layer in inner)
            {
                layers.Add(layer with
                {
                    InsetLeft = Math.Clamp(layer.InsetLeft + left, 0f, 0.45f),
                    InsetTop = Math.Clamp(layer.InsetTop + top, 0f, 0.45f),
                    InsetRight = Math.Clamp(layer.InsetRight + right, 0f, 0.45f),
                    InsetBottom = Math.Clamp(layer.InsetBottom + bottom, 0f, 0.45f),
                });
            }

            return layers;
        }

        if (string.Equals(node.TagName, "bitmap", StringComparison.OrdinalIgnoreCase))
        {
            var srcAttr = node.FindAttribute(AttrSrc, "src") ?? node.FindAttribute(AttrDrawable, "drawable");
            if (srcAttr is { DataType: TypeReference, Data: not 0 } srcRef)
            {
                var resolved = ResolveDrawableLayersById(zip, table, srcRef.Data, depth + 1, new HashSet<uint>(), out _, out _);
                layers.AddRange(resolved);
            }

            return layers;
        }

        if (string.Equals(node.TagName, "layer-list", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var item in node.Children)
            {
                if (!string.Equals(item.TagName, "item", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var dAttr = item.FindAttribute(AttrDrawable, "drawable");
                if (dAttr is { DataType: TypeReference, Data: not 0 } itemRef)
                {
                    var resolved = ResolveDrawableLayersById(zip, table, itemRef.Data, depth + 1, new HashSet<uint>(), out var sc, out _);
                    if (resolved.Count > 0) layers.AddRange(resolved);
                    else if (sc is not null) layers.Add(new ApkVectorLayer { SolidColorArgb = sc });
                }
                else
                {
                    foreach (var child in item.Children)
                    {
                        layers.AddRange(BuildDrawableLayersFromElement(zip, table, child, depth + 1));
                    }
                }
            }

            return layers;
        }

        if (string.Equals(node.TagName, "shape", StringComparison.OrdinalIgnoreCase))
        {
            var sc = TryExtractShapeSolidColor(node, table);
            if (sc is not null)
            {
                layers.Add(new ApkVectorLayer { SolidColorArgb = sc });
            }
        }

        return layers;
    }

    private static ApkVectorLayer? BuildVectorLayer(ZipArchive zip, ResourceTable table, AxmlNode vectorNode)
    {
        var vw = ReadFloatAttr(vectorNode.FindAttribute(AttrViewportWidth, "viewportWidth"))
            ?? ReadDimensionAttr(vectorNode.FindAttribute(AttrWidth, "width"))
            ?? 108f;
        var vh = ReadFloatAttr(vectorNode.FindAttribute(AttrViewportHeight, "viewportHeight"))
            ?? ReadDimensionAttr(vectorNode.FindAttribute(AttrHeight, "height"))
            ?? vw;

        if (vw <= 0f || vh <= 0f)
        {
            vw = 108f;
            vh = 108f;
        }

        var vectorTint = ResolveColorAttr(vectorNode.FindAttribute(AttrTint, "tint"), table);
        var rootGroup = BuildVectorGroup(zip, table, vectorNode, vectorTint);
        if (!HasGroupContent(rootGroup))
        {
            return null;
        }

        return new ApkVectorLayer
        {
            ViewportWidth = vw,
            ViewportHeight = vh,
            Root = rootGroup,
        };
    }

    private static ApkVectorGroup BuildVectorGroup(ZipArchive zip, ResourceTable table, AxmlNode node, uint? inheritedTint)
    {
        var clipPaths = new List<string>();
        var paths = new List<ApkVectorPath>();
        var children = new List<ApkVectorGroup>();

        foreach (var child in node.Children)
        {
            if (string.Equals(child.TagName, "group", StringComparison.OrdinalIgnoreCase))
            {
                var sub = BuildVectorGroup(zip, table, child, inheritedTint);
                if (HasGroupContent(sub))
                {
                    children.Add(sub);
                }
            }
            else if (string.Equals(child.TagName, "clip-path", StringComparison.OrdinalIgnoreCase))
            {
                var pd = child.FindAttribute(AttrPathData, "pathData")?.StringValue;
                if (!string.IsNullOrWhiteSpace(pd))
                {
                    clipPaths.Add(pd);
                }
            }
            else if (string.Equals(child.TagName, "path", StringComparison.OrdinalIgnoreCase))
            {
                var pd = child.FindAttribute(AttrPathData, "pathData")?.StringValue;
                if (string.IsNullOrWhiteSpace(pd))
                {
                    continue;
                }

                var fillAttr = child.FindAttribute(AttrFillColor, "fillColor");
                var strokeAttr = child.FindAttribute(AttrStrokeColor, "strokeColor");
                ResolvePaintAttr(zip, table, fillAttr, out var fillColor, out var fillGradient);
                ResolvePaintAttr(zip, table, strokeAttr, out var strokeColor, out var strokeGradient);

                if (fillColor is null && fillGradient is null && strokeColor is null && strokeGradient is null && inheritedTint is not null)
                {
                    fillColor = inheritedTint;
                }

                var fillAlpha = Math.Clamp(ReadFloatAttr(child.FindAttribute(AttrFillAlpha, "fillAlpha")) ?? 1f, 0f, 1f);
                var strokeAlpha = Math.Clamp(ReadFloatAttr(child.FindAttribute(AttrStrokeAlpha, "strokeAlpha")) ?? 1f, 0f, 1f);
                var strokeWidth = Math.Max(0f, ReadFloatAttr(child.FindAttribute(AttrStrokeWidth, "strokeWidth")) ?? 0f);
                var fillType = ReadIntAttr(child.FindAttribute(AttrFillType, "fillType")) ?? 0;
                var lineCap = ReadIntAttr(child.FindAttribute(AttrStrokeLineCap, "strokeLineCap")) ?? 0;
                var lineJoin = ReadIntAttr(child.FindAttribute(AttrStrokeLineJoin, "strokeLineJoin")) ?? 0;

                if (fillColor is null && fillGradient is null && (strokeWidth <= 0f || (strokeColor is null && strokeGradient is null)))
                {
                    continue;
                }

                paths.Add(new ApkVectorPath
                {
                    PathData = pd,
                    FillColorArgb = fillColor,
                    FillGradient = fillGradient,
                    FillAlpha = fillAlpha,
                    StrokeColorArgb = strokeColor,
                    StrokeGradient = strokeGradient,
                    StrokeWidth = strokeWidth,
                    StrokeAlpha = strokeAlpha,
                    FillRuleEvenOdd = fillType == 1,
                    StrokeLineCap = lineCap,
                    StrokeLineJoin = lineJoin,
                });
            }
        }

        return new ApkVectorGroup
        {
            TranslateX = ReadFloatAttr(node.FindAttribute(AttrTranslateX, "translateX")) ?? 0f,
            TranslateY = ReadFloatAttr(node.FindAttribute(AttrTranslateY, "translateY")) ?? 0f,
            ScaleX = ReadFloatAttr(node.FindAttribute(AttrScaleX, "scaleX")) ?? 1f,
            ScaleY = ReadFloatAttr(node.FindAttribute(AttrScaleY, "scaleY")) ?? 1f,
            Rotation = ReadFloatAttr(node.FindAttribute(AttrRotation, "rotation")) ?? 0f,
            PivotX = ReadFloatAttr(node.FindAttribute(AttrPivotX, "pivotX")) ?? 0f,
            PivotY = ReadFloatAttr(node.FindAttribute(AttrPivotY, "pivotY")) ?? 0f,
            ClipPaths = clipPaths,
            Paths = paths,
            Children = children,
        };
    }

    private static void ResolvePaintAttr(
        ZipArchive zip,
        ResourceTable table,
        AxmlAttribute? attr,
        out uint? colorArgb,
        out ApkVectorGradient? gradient)
    {
        colorArgb = null;
        gradient = null;
        if (attr is null)
        {
            return;
        }

        if (TryExtractInlineColor(attr.Value, out var inlineColor))
        {
            colorArgb = inlineColor;
            return;
        }

        if (attr.Value.DataType == TypeString && TryParseHexColor(attr.Value.StringValue, out var parsedStr))
        {
            colorArgb = parsedStr;
            return;
        }

        if (attr.Value.DataType == TypeReference && attr.Value.Data != 0)
        {
            var resolvedColor = table.ResolveColor(attr.Value.Data);
            if (resolvedColor is not null)
            {
                colorArgb = resolvedColor;
                return;
            }

            // AAPT2 compiles complex vector fills as res/drawable/$...__N.xml <gradient> files.
            var candidates = table.ResolveAllStringsByDensity(attr.Value.Data);
            foreach (var path in candidates)
            {
                var entry = zip.GetEntry(path);
                if (entry is null || entry.Length <= 0 || entry.Length > 64 * 1024)
                {
                    continue;
                }

                var bytes = ReadEntryBytes(entry);
                if (!IsBinaryAxmlHeader(bytes))
                {
                    continue;
                }

                var doc = ParseAxmlDocument(bytes);
                if (doc is null)
                {
                    continue;
                }

                if (string.Equals(doc.Root.TagName, "gradient", StringComparison.OrdinalIgnoreCase))
                {
                    gradient = ParseGradientNode(doc.Root, table);
                    if (gradient is not null)
                    {
                        return;
                    }
                }
                else if (string.Equals(doc.Root.TagName, "selector", StringComparison.OrdinalIgnoreCase))
                {
                    // ColorStateList fallback: pick first item color.
                    foreach (var item in doc.Root.Children)
                    {
                        var c = ResolveColorAttr(item.FindAttribute(AttrColor, "color"), table);
                        if (c is not null)
                        {
                            colorArgb = c;
                            return;
                        }
                    }
                }
            }
        }
    }

    private static ApkVectorGradient? ParseGradientNode(AxmlNode node, ResourceTable table)
    {
        var type = ReadIntAttr(node.FindAttribute(AttrType, "type")) ?? 0;
        var startX = ReadFloatAttr(node.FindAttribute(AttrStartX, "startX")) ?? 0f;
        var startY = ReadFloatAttr(node.FindAttribute(AttrStartY, "startY")) ?? 0f;
        var endX = ReadFloatAttr(node.FindAttribute(AttrEndX, "endX")) ?? 0f;
        var endY = ReadFloatAttr(node.FindAttribute(AttrEndY, "endY")) ?? 0f;
        var centerX = ReadFloatAttr(node.FindAttribute(AttrCenterX, "centerX")) ?? 0f;
        var centerY = ReadFloatAttr(node.FindAttribute(AttrCenterY, "centerY")) ?? 0f;
        var radius = ReadFloatAttr(node.FindAttribute(AttrGradientRadius, "gradientRadius")) ?? 0f;
        var angle = ReadFloatAttr(node.FindAttribute(AttrAngle, "angle"));

        var stops = new List<ApkVectorGradientStop>();
        foreach (var child in node.Children)
        {
            if (!string.Equals(child.TagName, "item", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stopColor = ResolveColorAttr(child.FindAttribute(AttrColor, "color"), table);
            if (stopColor is null)
            {
                continue;
            }

            var offset = Math.Clamp(ReadFloatAttr(child.FindAttribute(AttrOffset, "offset")) ?? (stops.Count == 0 ? 0f : 1f), 0f, 1f);
            stops.Add(new ApkVectorGradientStop(offset, stopColor.Value));
        }

        if (stops.Count == 0)
        {
            var startColor = ResolveColorAttr(node.FindAttribute(AttrStartColor, "startColor"), table);
            var centerColor = ResolveColorAttr(node.FindAttribute(AttrCenterColor, "centerColor"), table);
            var endColor = ResolveColorAttr(node.FindAttribute(AttrEndColor, "endColor"), table);
            if (startColor is not null) stops.Add(new ApkVectorGradientStop(0f, startColor.Value));
            if (centerColor is not null) stops.Add(new ApkVectorGradientStop(0.5f, centerColor.Value));
            if (endColor is not null) stops.Add(new ApkVectorGradientStop(1f, endColor.Value));
        }

        if (stops.Count == 0)
        {
            return null;
        }

        return new ApkVectorGradient
        {
            GradientType = type,
            StartX = startX,
            StartY = startY,
            EndX = endX,
            EndY = endY,
            CenterX = centerX,
            CenterY = centerY,
            Radius = radius,
            AngleDegrees = angle,
            Stops = stops.OrderBy(s => s.Offset).ToArray(),
        };
    }

    private static uint? TryExtractShapeSolidColor(AxmlNode shapeRoot, ResourceTable table)
    {
        foreach (var child in shapeRoot.Children)
        {
            if (string.Equals(child.TagName, "solid", StringComparison.OrdinalIgnoreCase))
            {
                var c = ResolveColorAttr(child.FindAttribute(AttrColor, "color"), table);
                if (c is not null)
                {
                    return c;
                }
            }
        }

        return null;
    }

    private static ApkVectorGradient? TryExtractShapeGradient(AxmlNode shapeRoot, ResourceTable table)
    {
        foreach (var child in shapeRoot.Children)
        {
            if (string.Equals(child.TagName, "gradient", StringComparison.OrdinalIgnoreCase))
            {
                var g = ParseGradientNode(child, table);
                if (g is not null)
                {
                    return g;
                }
            }
        }

        return null;
    }

    private static uint? ResolveColorAttr(AxmlAttribute? attr, ResourceTable table)
    {
        if (attr is null)
        {
            return null;
        }

        if (TryExtractInlineColor(attr.Value, out var inlineColor))
        {
            return inlineColor;
        }

        if (attr.Value.DataType == TypeString && TryParseHexColor(attr.Value.StringValue, out var hex))
        {
            return hex;
        }

        if (attr.Value.DataType == TypeReference && attr.Value.Data != 0)
        {
            return table.ResolveColor(attr.Value.Data);
        }

        return null;
    }

    private static bool TryExtractInlineColor(AxmlAttribute attr, out uint argb) =>
        TryDecodeColorValue(attr.DataType, attr.Data, out argb);

    private static bool TryDecodeColorValue(byte dataType, uint data, out uint argb)
    {
        switch (dataType)
        {
            case TypeIntColorArgb8:
                argb = data;
                return true;
            case TypeIntColorRgb8:
                argb = 0xFF000000u | (data & 0x00FFFFFFu);
                return true;
            case TypeIntColorArgb4:
                if (data <= 0xFFFFu)
                {
                    var a = (data >> 12) & 0xFu;
                    var r = (data >> 8) & 0xFu;
                    var g = (data >> 4) & 0xFu;
                    var b = data & 0xFu;
                    argb = ((a * 17u) << 24) | ((r * 17u) << 16) | ((g * 17u) << 8) | (b * 17u);
                }
                else
                {
                    argb = data;
                }

                return true;
            case TypeIntColorRgb4:
                if (data <= 0xFFFu)
                {
                    var r = (data >> 8) & 0xFu;
                    var g = (data >> 4) & 0xFu;
                    var b = data & 0xFu;
                    argb = 0xFF000000u | ((r * 17u) << 16) | ((g * 17u) << 8) | (b * 17u);
                }
                else
                {
                    argb = 0xFF000000u | (data & 0x00FFFFFFu);
                }

                return true;
            default:
                argb = 0;
                return false;
        }
    }

    private static bool TryParseHexColor(string? value, out uint argb)
    {
        argb = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var s = value.Trim();
        if (!s.StartsWith('#'))
        {
            return false;
        }

        var hex = s[1..];
        if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            argb = 0xFF000000u | rgb;
            return true;
        }

        if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var full))
        {
            argb = full;
            return true;
        }

        return false;
    }

    private static float? ReadFloatAttr(AxmlAttribute? attr)
    {
        if (attr is null)
        {
            return null;
        }

        return attr.Value.DataType switch
        {
            TypeFloat => BitConverter.Int32BitsToSingle((int)attr.Value.Data),
            TypeIntDec or TypeIntHex => (int)attr.Value.Data,
            TypeDimension or TypeFraction => DecodeComplexFloat(attr.Value.Data),
            TypeString when float.TryParse(attr.Value.StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) => f,
            _ => null,
        };
    }

    private static float? ReadDimensionAttr(AxmlAttribute? attr)
    {
        if (attr is null)
        {
            return null;
        }

        return attr.Value.DataType == TypeDimension
            ? DecodeComplexFloat(attr.Value.Data)
            : ReadFloatAttr(attr);
    }

    private static float? ReadFractionOrRatio(AxmlAttribute? attr, float referenceSize)
    {
        if (attr is null)
        {
            return null;
        }

        if (attr.Value.DataType == TypeFraction)
        {
            return DecodeComplexFloat(attr.Value.Data);
        }

        if (attr.Value.DataType == TypeDimension && referenceSize > 0f)
        {
            return DecodeComplexFloat(attr.Value.Data) / referenceSize;
        }

        return null;
    }

    private static int? ReadIntAttr(AxmlAttribute? attr)
    {
        if (attr is null)
        {
            return null;
        }

        return attr.Value.DataType switch
        {
            TypeIntDec or TypeIntHex => (int)attr.Value.Data,
            TypeFloat => (int)BitConverter.Int32BitsToSingle((int)attr.Value.Data),
            _ => null,
        };
    }

    private static float DecodeComplexFloat(uint data)
    {
        var mantissa = (int)(data & 0xFFFFFF00u);
        var radix = (int)((data >> 4) & 0x3u);
        return mantissa * ComplexRadixMults[radix];
    }

    private static bool HasRenderableContent(ApkVectorIcon icon) =>
        icon.Layers.Any(l => l.RasterBytes is { Length: > 0 } || l.SolidColorArgb is not null || HasGroupContent(l.Root));

    private static bool HasGroupContent(ApkVectorGroup group) =>
        group.Paths.Count > 0 || group.Children.Any(HasGroupContent);

    private static bool IsRasterImagePath(string path) =>
        path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);

    public static bool HasRasterMagicBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return true; // PNG
        }

        if (bytes.Length >= 12
            && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
        {
            return true; // WEBP
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return true; // JPEG
        }

        return false;
    }

    private static bool IsBinaryAxmlHeader(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && bytes[0] == 0x03 && bytes[1] == 0x00 && bytes[2] == 0x08 && bytes[3] == 0x00;

    private readonly record struct AxmlAttribute(uint ResId, string Name, byte DataType, uint Data, string? StringValue);

    private sealed class AxmlNode(string tagName, List<AxmlAttribute> attributes)
    {
        public string TagName { get; } = tagName;

        public List<AxmlAttribute> Attributes { get; } = attributes;

        public List<AxmlNode> Children { get; } = [];

        public AxmlAttribute? FindAttribute(uint resId, string name)
        {
            foreach (var attr in Attributes)
            {
                if (attr.ResId == resId)
                {
                    return attr;
                }
            }

            foreach (var attr in Attributes)
            {
                if (string.Equals(attr.Name, name, StringComparison.Ordinal))
                {
                    return attr;
                }
            }

            return null;
        }
    }

    private sealed record AxmlDocument(AxmlNode Root);

    private static AxmlDocument? ParseAxmlDocument(byte[] data)
    {
        try
        {
            if (data.Length < 8)
            {
                return null;
            }

            using var ms = new MemoryStream(data, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8);

            var rootType = br.ReadUInt16();
            var rootHeaderSize = br.ReadUInt16();
            var rootSize = br.ReadUInt32();
            if (rootType != ChunkXml || rootSize > data.Length)
            {
                return null;
            }

            ms.Position = rootHeaderSize;
            string[]? strings = null;
            uint[]? resMap = null;
            var stack = new Stack<AxmlNode>();
            AxmlNode? root = null;

            while (ms.Position + 8 <= rootSize)
            {
                var chunkStart = ms.Position;
                var type = br.ReadUInt16();
                var headerSize = br.ReadUInt16();
                var chunkSize = br.ReadUInt32();
                if (chunkSize < 8 || chunkStart + chunkSize > rootSize)
                {
                    break;
                }

                if (type == ChunkStringPool)
                {
                    strings = ReadStringPool(data, (int)chunkStart, (int)chunkSize);
                }
                else if (type == ChunkXmlResourceMap)
                {
                    var count = (int)((chunkSize - headerSize) / 4);
                    resMap = new uint[count];
                    ms.Position = chunkStart + headerSize;
                    for (var i = 0; i < count; i++)
                    {
                        resMap[i] = br.ReadUInt32();
                    }
                }
                else if (type == ChunkXmlStartElement && strings is not null)
                {
                    if (chunkStart + headerSize + 20 <= chunkStart + chunkSize)
                    {
                        ms.Position = chunkStart + headerSize;
                        _ = br.ReadInt32(); // ns
                        var nameIdx = br.ReadInt32();
                        var attrStart = br.ReadUInt16();
                        var attrSize = br.ReadUInt16();
                        var attrCount = br.ReadUInt16();

                        var tagName = (uint)nameIdx < (uint)strings.Length ? strings[nameIdx] : string.Empty;
                        var attrs = new List<AxmlAttribute>(attrCount);
                        var attrBase = chunkStart + headerSize + attrStart;

                        for (var i = 0; i < attrCount; i++)
                        {
                            var pos = attrBase + (i * attrSize);
                            if (pos + 20 > chunkStart + chunkSize)
                            {
                                break;
                            }

                            ms.Position = pos;
                            _ = br.ReadInt32(); // attr ns
                            var attrNameIdx = br.ReadInt32();
                            var rawValueIdx = br.ReadInt32();
                            _ = br.ReadUInt16(); // value size
                            _ = br.ReadByte(); // res0
                            var dataType = br.ReadByte();
                            var attrData = br.ReadUInt32();

                            var attrResId = (resMap is not null && (uint)attrNameIdx < (uint)resMap.Length)
                                ? resMap[attrNameIdx]
                                : 0u;
                            var attrName = (uint)attrNameIdx < (uint)strings.Length ? strings[attrNameIdx] : string.Empty;
                            string? strVal = null;
                            if (dataType == TypeString && attrData < (uint)strings.Length)
                            {
                                strVal = strings[attrData];
                            }
                            else if ((uint)rawValueIdx < (uint)strings.Length)
                            {
                                strVal = strings[rawValueIdx];
                            }

                            attrs.Add(new AxmlAttribute(attrResId, attrName, dataType, attrData, strVal));
                        }

                        var node = new AxmlNode(tagName, attrs);
                        if (stack.Count > 0)
                        {
                            stack.Peek().Children.Add(node);
                        }
                        else
                        {
                            root ??= node;
                        }

                        stack.Push(node);
                    }
                }
                else if (type == ChunkXmlEndElement)
                {
                    if (stack.Count > 0)
                    {
                        stack.Pop();
                    }
                }

                ms.Position = chunkStart + chunkSize;
            }

            return root is not null ? new AxmlDocument(root) : null;
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct ManifestAppInfo(uint IconResId, uint RoundIconResId, uint LabelResId, string? LiteralLabel);

    private static ManifestAppInfo ParseManifestApplication(ZipArchiveEntry entry)
    {
        try
        {
            var data = ReadEntryBytes(entry);
            if (data.Length < 8)
            {
                return default;
            }

            using var ms = new MemoryStream(data, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8);

            var rootType = br.ReadUInt16();
            var rootHeaderSize = br.ReadUInt16();
            var rootSize = br.ReadUInt32();
            if (rootType != ChunkXml || rootSize > data.Length)
            {
                return default;
            }

            ms.Position = rootHeaderSize;
            string[]? strings = null;
            uint[]? resMap = null;

            uint bestIcon = 0;
            uint bestRoundIcon = 0;
            uint bestLabelId = 0;
            string? bestLiteralLabel = null;

            while (ms.Position + 8 <= rootSize)
            {
                var chunkStart = ms.Position;
                var type = br.ReadUInt16();
                var headerSize = br.ReadUInt16();
                var chunkSize = br.ReadUInt32();
                if (chunkSize < 8 || chunkStart + chunkSize > rootSize)
                {
                    break;
                }

                if (type == ChunkStringPool)
                {
                    strings = ReadStringPool(data, (int)chunkStart, (int)chunkSize);
                }
                else if (type == ChunkXmlResourceMap)
                {
                    var count = (int)((chunkSize - headerSize) / 4);
                    resMap = new uint[count];
                    ms.Position = chunkStart + headerSize;
                    for (var i = 0; i < count; i++)
                    {
                        resMap[i] = br.ReadUInt32();
                    }
                }
                else if (type == ChunkXmlStartElement && strings is not null)
                {
                    if (chunkStart + headerSize + 20 <= chunkStart + chunkSize)
                    {
                        ms.Position = chunkStart + headerSize;
                        _ = br.ReadInt32(); // ns
                        var nameIdx = br.ReadInt32();
                        var attrStart = br.ReadUInt16();
                        var attrSize = br.ReadUInt16();
                        var attrCount = br.ReadUInt16();

                        var tagName = (uint)nameIdx < (uint)strings.Length ? strings[nameIdx] : string.Empty;
                        var isApplication = string.Equals(tagName, "application", StringComparison.Ordinal);
                        var isActivity = string.Equals(tagName, "activity", StringComparison.Ordinal)
                            || string.Equals(tagName, "activity-alias", StringComparison.Ordinal);

                        if (isApplication || (isActivity && bestIcon == 0))
                        {
                            var attrBase = chunkStart + headerSize + attrStart;
                            for (var i = 0; i < attrCount; i++)
                            {
                                var pos = attrBase + (i * attrSize);
                                if (pos + 20 > chunkStart + chunkSize)
                                {
                                    break;
                                }

                                ms.Position = pos;
                                _ = br.ReadInt32(); // attr ns
                                var attrNameIdx = br.ReadInt32();
                                var rawValueIdx = br.ReadInt32();
                                _ = br.ReadUInt16(); // value size
                                _ = br.ReadByte(); // res0
                                var dataType = br.ReadByte();
                                var attrData = br.ReadUInt32();

                                var attrResId = (resMap is not null && (uint)attrNameIdx < (uint)resMap.Length)
                                    ? resMap[attrNameIdx]
                                    : 0u;
                                var attrName = (uint)attrNameIdx < (uint)strings.Length ? strings[attrNameIdx] : string.Empty;

                                if ((attrResId == AttrRoundIcon || string.Equals(attrName, "roundIcon", StringComparison.Ordinal))
                                    && dataType == TypeReference && attrData != 0)
                                {
                                    if (isApplication || bestRoundIcon == 0) bestRoundIcon = attrData;
                                }
                                else if ((attrResId == AttrIcon || string.Equals(attrName, "icon", StringComparison.Ordinal))
                                         && dataType == TypeReference && attrData != 0)
                                {
                                    if (isApplication || bestIcon == 0) bestIcon = attrData;
                                }
                                else if (attrResId == AttrLabel || string.Equals(attrName, "label", StringComparison.Ordinal))
                                {
                                    if (dataType == TypeReference && attrData != 0 && (isApplication || bestLabelId == 0))
                                    {
                                        bestLabelId = attrData;
                                    }
                                    else if (dataType == TypeString && (uint)rawValueIdx < (uint)strings.Length && (isApplication || bestLiteralLabel is null))
                                    {
                                        bestLiteralLabel = strings[rawValueIdx];
                                    }
                                }
                            }

                            if (isApplication && (bestIcon != 0 || bestRoundIcon != 0))
                            {
                                break;
                            }
                        }
                    }
                }

                ms.Position = chunkStart + chunkSize;
            }

            return new ManifestAppInfo(bestIcon, bestRoundIcon, bestLabelId, bestLiteralLabel);
        }
        catch
        {
            return default;
        }
    }

    private static List<uint> ParseDrawableReferencesFromXml(ZipArchiveEntry entry)
    {
        var ids = new List<uint>();
        try
        {
            var data = ReadEntryBytes(entry);
            if (data.Length < 8)
            {
                return ids;
            }

            using var ms = new MemoryStream(data, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8);

            if (br.ReadUInt16() != ChunkXml)
            {
                return ids;
            }

            var headerSize = br.ReadUInt16();
            var rootSize = br.ReadUInt32();
            ms.Position = headerSize;

            string[]? strings = null;
            uint[]? resMap = null;
            var foregroundIds = new List<uint>();
            var otherIds = new List<uint>();

            while (ms.Position + 8 <= Math.Min(rootSize, (uint)data.Length))
            {
                var chunkStart = ms.Position;
                var type = br.ReadUInt16();
                var chHeader = br.ReadUInt16();
                var chSize = br.ReadUInt32();
                if (chSize < 8 || chunkStart + chSize > data.Length)
                {
                    break;
                }

                if (type == ChunkStringPool)
                {
                    strings = ReadStringPool(data, (int)chunkStart, (int)chSize);
                }
                else if (type == ChunkXmlResourceMap)
                {
                    var count = (int)((chSize - chHeader) / 4);
                    resMap = new uint[count];
                    ms.Position = chunkStart + chHeader;
                    for (var i = 0; i < count; i++)
                    {
                        resMap[i] = br.ReadUInt32();
                    }
                }
                else if (type == ChunkXmlStartElement && strings is not null)
                {
                    if (chunkStart + chHeader + 20 <= chunkStart + chSize)
                    {
                        ms.Position = chunkStart + chHeader;
                        _ = br.ReadInt32();
                        var nameIdx = br.ReadInt32();
                        var attrStart = br.ReadUInt16();
                        var attrSize = br.ReadUInt16();
                        var attrCount = br.ReadUInt16();
                        var tagName = (uint)nameIdx < (uint)strings.Length ? strings[nameIdx] : string.Empty;
                        var isForeground = string.Equals(tagName, "foreground", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(tagName, "bitmap", StringComparison.OrdinalIgnoreCase);
                        var isBackground = string.Equals(tagName, "background", StringComparison.OrdinalIgnoreCase);

                        var attrBase = chunkStart + chHeader + attrStart;
                        for (var i = 0; i < attrCount; i++)
                        {
                            var pos = attrBase + (i * attrSize);
                            if (pos + 20 > chunkStart + chSize) break;

                            ms.Position = pos;
                            _ = br.ReadInt32();
                            var attrNameIdx = br.ReadInt32();
                            _ = br.ReadInt32();
                            _ = br.ReadUInt16();
                            _ = br.ReadByte();
                            var dataType = br.ReadByte();
                            var attrData = br.ReadUInt32();

                            var attrResId = (resMap is not null && (uint)attrNameIdx < (uint)resMap.Length)
                                ? resMap[attrNameIdx]
                                : 0u;
                            var attrName = (uint)attrNameIdx < (uint)strings.Length ? strings[attrNameIdx] : string.Empty;

                            if (dataType == TypeReference && attrData != 0
                                && (attrResId == AttrDrawable
                                    || attrResId == AttrSrc
                                    || string.Equals(attrName, "drawable", StringComparison.Ordinal)
                                    || string.Equals(attrName, "src", StringComparison.Ordinal)))
                            {
                                if (isForeground) foregroundIds.Add(attrData);
                                else if (!isBackground) otherIds.Add(attrData);
                            }
                        }
                    }
                }

                ms.Position = chunkStart + chSize;
            }

            ids.AddRange(foregroundIds);
            ids.AddRange(otherIds);
        }
        catch
        {
        }

        return ids;
    }

    private sealed class ResourceTable(string[] globalStrings)
    {
        private readonly Dictionary<uint, List<(int Density, string Value)>> _stringEntries = new();
        private readonly Dictionary<uint, List<(int Density, uint TargetResId)>> _refEntries = new();
        private readonly Dictionary<uint, List<(int Density, uint ColorArgb)>> _colorEntries = new();

        public string[] GlobalStrings { get; } = globalStrings;

        public void AddStringEntry(uint resId, int density, string value)
        {
            if (!_stringEntries.TryGetValue(resId, out var list))
            {
                list = [];
                _stringEntries[resId] = list;
            }

            list.Add((density, value));
        }

        public void AddReferenceEntry(uint resId, int density, uint targetResId)
        {
            if (targetResId == 0 || targetResId == resId)
            {
                return;
            }

            if (!_refEntries.TryGetValue(resId, out var list))
            {
                list = [];
                _refEntries[resId] = list;
            }

            list.Add((density, targetResId));
        }

        public void AddColorEntry(uint resId, int density, uint colorArgb)
        {
            if (!_colorEntries.TryGetValue(resId, out var list))
            {
                list = [];
                _colorEntries[resId] = list;
            }

            list.Add((density, colorArgb));
        }

        public string? ResolveBestString(uint resId) =>
            ResolveBestStringRecursive(resId, depth: 0, new HashSet<uint>());

        private string? ResolveBestStringRecursive(uint resId, int depth, HashSet<uint> visited)
        {
            if (depth > 6 || resId == 0 || !visited.Add(resId))
            {
                return null;
            }

            if (_stringEntries.TryGetValue(resId, out var list) && list.Count > 0)
            {
                // Prefer default/neutral config (density == 0) for text strings
                return list.OrderBy(x => x.Density == 0 ? 0 : 1).First().Value;
            }

            if (_refEntries.TryGetValue(resId, out var refs))
            {
                foreach (var (_, target) in refs.OrderBy(x => x.Density == 0 ? 0 : 1))
                {
                    var resolved = ResolveBestStringRecursive(target, depth + 1, visited);
                    if (!string.IsNullOrEmpty(resolved))
                    {
                        return resolved;
                    }
                }
            }

            return null;
        }

        public uint? ResolveColor(uint resId) =>
            ResolveColorRecursive(resId, depth: 0, new HashSet<uint>());

        private uint? ResolveColorRecursive(uint resId, int depth, HashSet<uint> visited)
        {
            if (depth > 6 || resId == 0 || !visited.Add(resId))
            {
                return null;
            }

            if (_colorEntries.TryGetValue(resId, out var colors) && colors.Count > 0)
            {
                return colors.OrderBy(x => x.Density == 0 ? 0 : 1).First().ColorArgb;
            }

            if (_stringEntries.TryGetValue(resId, out var strings))
            {
                foreach (var (_, val) in strings.OrderBy(x => x.Density == 0 ? 0 : 1))
                {
                    if (TryParseHexColor(val, out var parsed))
                    {
                        return parsed;
                    }
                }
            }

            if (_refEntries.TryGetValue(resId, out var refs))
            {
                foreach (var (_, target) in refs.OrderBy(x => x.Density == 0 ? 0 : 1))
                {
                    var resolved = ResolveColorRecursive(target, depth + 1, visited);
                    if (resolved is not null)
                    {
                        return resolved;
                    }
                }
            }

            return null;
        }

        public IReadOnlyList<string> ResolveAllStringsByDensity(uint resId)
        {
            var collected = new List<(int Density, string Value)>();
            CollectStringsRecursive(resId, inheritedDensity: 0, depth: 0, new HashSet<uint>(), collected);
            if (collected.Count == 0)
            {
                return [];
            }

            // Rank densities: 640 (xxxhdpi) > 480 (xxhdpi) > 320 (xhdpi) > 240 (hdpi) > 160 (mdpi) > default (0) > anydpi (65534)
            return collected
                .OrderByDescending(x => ScoreDensity(x.Density, x.Value))
                .Select(x => x.Value)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        private void CollectStringsRecursive(
            uint resId,
            int inheritedDensity,
            int depth,
            HashSet<uint> visited,
            List<(int Density, string Value)> output)
        {
            if (depth > 6 || resId == 0 || !visited.Add(resId))
            {
                return;
            }

            if (_stringEntries.TryGetValue(resId, out var list))
            {
                foreach (var item in list)
                {
                    output.Add((item.Density != 0 ? item.Density : inheritedDensity, item.Value));
                }
            }

            if (_refEntries.TryGetValue(resId, out var refs))
            {
                foreach (var (density, target) in refs)
                {
                    CollectStringsRecursive(target, density != 0 ? density : inheritedDensity, depth + 1, visited, output);
                }
            }
        }

        private static int ScoreDensity(int density, string value)
        {
            var rasterBonus = IsRasterImagePath(value) ? 10_000 : (!value.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? 5_000 : 0);
            var dScore = density switch
            {
                640 => 900,
                480 => 850,
                320 => 750,
                240 => 650,
                213 => 600,
                160 => 500,
                120 => 400,
                0 => 300,
                65534 => 200, // anydpi
                _ => 250,
            };
            return rasterBonus + dScore;
        }
    }

    private static ResourceTable? ParseResourceTable(ZipArchiveEntry entry)
    {
        try
        {
            // Cap ARSC read at 32 MiB to keep memory bounded
            if (entry.Length <= 0 || entry.Length > 32 * 1024 * 1024)
            {
                return null;
            }

            var data = ReadEntryBytes(entry);
            if (data.Length < 12)
            {
                return null;
            }

            using var ms = new MemoryStream(data, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8);

            var rootType = br.ReadUInt16();
            var rootHeaderSize = br.ReadUInt16();
            var rootSize = br.ReadUInt32();
            if (rootType != ChunkTable || rootSize > data.Length)
            {
                return null;
            }

            ms.Position = rootHeaderSize;
            string[]? globalStrings = null;
            ResourceTable? table = null;

            while (ms.Position + 8 <= rootSize)
            {
                var chunkStart = ms.Position;
                var type = br.ReadUInt16();
                var headerSize = br.ReadUInt16();
                var chunkSize = br.ReadUInt32();
                if (chunkSize < 8 || chunkStart + chunkSize > rootSize)
                {
                    break;
                }

                if (type == ChunkStringPool && globalStrings is null)
                {
                    globalStrings = ReadStringPool(data, (int)chunkStart, (int)chunkSize);
                    table = new ResourceTable(globalStrings);
                }
                else if (type == ChunkTablePackage && table is not null)
                {
                    ParsePackageChunk(data, (int)chunkStart, headerSize, (int)chunkSize, table);
                }

                ms.Position = chunkStart + chunkSize;
            }

            return table;
        }
        catch
        {
            return null;
        }
    }

    private static void ParsePackageChunk(byte[] data, int pkgStart, ushort pkgHeaderSize, int pkgSize, ResourceTable table)
    {
        using var ms = new MemoryStream(data, pkgStart, pkgSize, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        ms.Position = 8;
        var packageId = br.ReadUInt32(); // usually 0x7f
        if (packageId == 0)
        {
            return;
        }

        ms.Position = pkgHeaderSize;
        while (ms.Position + 8 <= pkgSize)
        {
            var chunkStart = ms.Position;
            var type = br.ReadUInt16();
            var headerSize = br.ReadUInt16();
            var chunkSize = br.ReadUInt32();
            if (chunkSize < 8 || chunkStart + chunkSize > pkgSize)
            {
                break;
            }

            if (type == ChunkTableTypeSpec)
            {
                // Skip type spec
            }
            else if (type == ChunkTableType)
            {
                ParseTypeChunk(data, pkgStart + (int)chunkStart, headerSize, (int)chunkSize, packageId, table);
            }

            ms.Position = chunkStart + chunkSize;
        }
    }

    private static void ParseTypeChunk(byte[] data, int typeStart, ushort headerSize, int chunkSize, uint packageId, ResourceTable table)
    {
        if (headerSize < 36 || typeStart + chunkSize > data.Length)
        {
            return;
        }

        using var ms = new MemoryStream(data, typeStart, chunkSize, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        ms.Position = 8;
        var typeId = br.ReadByte();
        var flags = br.ReadByte();
        _ = br.ReadUInt16(); // res1
        var entryCount = br.ReadUInt32();
        var entriesStart = br.ReadUInt32();

        // ResTable_config begins at offset 20: size(4) + imsi(4) + locale(4) + orientation(1) + touchscreen(1) + density(2) => offset 34
        var density = 0;
        if (headerSize >= 36)
        {
            ms.Position = 34;
            density = br.ReadUInt16();
        }

        var isSparse = (flags & 0x01) != 0;
        var isOffset16 = (flags & 0x02) != 0;

        var offsetsBase = headerSize;

        for (uint i = 0; i < entryCount; i++)
        {
            uint entryIndex = i;
            uint offset;

            if (isSparse)
            {
                if (offsetsBase + ((i + 1) * 4) > entriesStart) break;
                ms.Position = offsetsBase + (i * 4);
                entryIndex = br.ReadUInt16();
                offset = (uint)br.ReadUInt16() * 4u;
            }
            else if (isOffset16)
            {
                if (offsetsBase + ((i + 1) * 2) > entriesStart) break;
                ms.Position = offsetsBase + (i * 2);
                var raw16 = br.ReadUInt16();
                if (raw16 == 0xFFFF) continue;
                offset = (uint)raw16 * 4u;
            }
            else
            {
                if (offsetsBase + ((i + 1) * 4) > entriesStart) break;
                ms.Position = offsetsBase + (i * 4);
                offset = br.ReadUInt32();
                if (offset == 0xFFFFFFFF) continue;
            }

            var entryPos = entriesStart + offset;
            if (entryPos + 8 > chunkSize)
            {
                continue;
            }

            ms.Position = entryPos;
            var entrySizeOrKey = br.ReadUInt16();
            var entryFlags = br.ReadUInt16();
            var keyOrCompactData = br.ReadUInt32();

            byte dataType;
            uint valueData;

            if ((entryFlags & EntryFlagCompact) != 0)
            {
                // Android 14+ AAPT2 compact ResTable_entry: value type in high byte of flags, value in second uint32
                dataType = (byte)((entryFlags >> 8) & 0xFF);
                valueData = keyOrCompactData;
            }
            else
            {
                // Complex/bag entries do not carry a single scalar Res_value
                if ((entryFlags & EntryFlagComplex) != 0)
                {
                    continue;
                }

                var valPos = entryPos + entrySizeOrKey;
                if (valPos + 8 > chunkSize)
                {
                    continue;
                }

                ms.Position = valPos;
                _ = br.ReadUInt16(); // val size
                _ = br.ReadByte(); // res0
                dataType = br.ReadByte();
                valueData = br.ReadUInt32();
            }

            var resId = (packageId << 24) | ((uint)typeId << 16) | entryIndex;
            if (dataType == TypeString && valueData < (uint)table.GlobalStrings.Length)
            {
                var valStr = table.GlobalStrings[valueData];
                if (!string.IsNullOrEmpty(valStr))
                {
                    table.AddStringEntry(resId, density, valStr);
                }
            }
            else if (dataType == TypeReference && valueData != 0)
            {
                table.AddReferenceEntry(resId, density, valueData);
            }
            else if (TryDecodeColorValue(dataType, valueData, out var argb))
            {
                table.AddColorEntry(resId, density, argb);
            }
        }
    }

    private static string[] ReadStringPool(byte[] data, int chunkStart, int chunkSize)
    {
        if (chunkSize < 28 || chunkStart + chunkSize > data.Length)
        {
            return [];
        }

        using var ms = new MemoryStream(data, chunkStart, chunkSize, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        ms.Position = 8;
        var stringCount = br.ReadUInt32();
        _ = br.ReadUInt32(); // styleCount
        var flags = br.ReadUInt32();
        var stringsStart = br.ReadUInt32();
        _ = br.ReadUInt32(); // stylesStart

        var isUtf8 = (flags & (1u << 8)) != 0;
        var count = (int)Math.Min(stringCount, 200_000u);
        var offsets = new uint[count];
        for (var i = 0; i < count; i++)
        {
            offsets[i] = br.ReadUInt32();
        }

        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            var pos = (int)(stringsStart + offsets[i]);
            if (pos < 0 || pos >= chunkSize)
            {
                result[i] = string.Empty;
                continue;
            }

            ms.Position = pos;
            try
            {
                if (isUtf8)
                {
                    _ = ReadLength8(br); // utf16 char len
                    var byteLen = ReadLength8(br);
                    if (ms.Position + byteLen > chunkSize)
                    {
                        result[i] = string.Empty;
                        continue;
                    }

                    result[i] = Encoding.UTF8.GetString(br.ReadBytes(byteLen));
                }
                else
                {
                    var charLen = ReadLength16(br);
                    var byteLen = charLen * 2;
                    if (ms.Position + byteLen > chunkSize)
                    {
                        result[i] = string.Empty;
                        continue;
                    }

                    result[i] = Encoding.Unicode.GetString(br.ReadBytes(byteLen));
                }
            }
            catch
            {
                result[i] = string.Empty;
            }
        }

        return result;
    }

    private static int ReadLength8(BinaryReader br)
    {
        var first = br.ReadByte();
        if ((first & 0x80) != 0)
        {
            return ((first & 0x7F) << 8) | br.ReadByte();
        }

        return first;
    }

    private static int ReadLength16(BinaryReader br)
    {
        var first = br.ReadUInt16();
        if ((first & 0x8000) != 0)
        {
            return ((first & 0x7FFF) << 16) | br.ReadUInt16();
        }

        return first;
    }

    public static byte[]? HeuristicScanRasterIcon(ZipArchive zip)
    {
        ZipArchiveEntry? bestEntry = null;
        var bestScore = int.MinValue;

        foreach (var entry in zip.Entries)
        {
            if (entry.Length <= 0 || entry.Length > 2 * 1024 * 1024)
            {
                continue;
            }

            var name = entry.FullName;
            if (!name.StartsWith("res/", StringComparison.OrdinalIgnoreCase) || !IsRasterImagePath(name))
            {
                continue;
            }

            var lower = name.ToLowerInvariant();
            if (lower.EndsWith(".9.png", StringComparison.Ordinal))
            {
                continue;
            }

            var score = 0;
            if (lower.Contains("ic_launcher_round")) score += 500;
            else if (lower.Contains("ic_launcher.")) score += 480;
            else if (lower.Contains("ic_launcher_foreground")) score += 340;
            else if (lower.Contains("ic_launcher")) score += 420;
            else if (lower.Contains("launcher")) score += 360;
            else if (lower.Contains("app_icon") || lower.Contains("ic_app")) score += 340;
            else if (lower.Contains("icon")) score += 220;
            else continue;

            if (lower.Contains("xxxhdpi")) score += 90;
            else if (lower.Contains("xxhdpi")) score += 80;
            else if (lower.Contains("xhdpi")) score += 65;
            else if (lower.Contains("hdpi")) score += 50;
            else if (lower.Contains("mdpi")) score += 30;
            else if (lower.Contains("mipmap")) score += 45;

            if (lower.Contains("foreground") || lower.Contains("background") || lower.Contains("monochrome"))
            {
                score -= 120;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestEntry = entry;
            }
        }

        return bestEntry is not null ? ReadEntryBytes(bestEntry) : null;
    }

    private static byte[] PeekEntryHeader(ZipArchiveEntry entry, int maxBytes)
    {
        using var s = entry.Open();
        var buf = new byte[maxBytes];
        var read = 0;
        while (read < maxBytes)
        {
            var n = s.Read(buf, read, maxBytes - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        return read == maxBytes ? buf : buf[..read];
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream((int)Math.Min(entry.Length, 4 * 1024 * 1024));
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
