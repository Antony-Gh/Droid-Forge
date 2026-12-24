using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DroidForge.Application.Services;

namespace DroidForge.Desktop.Services;

/// <summary>
/// Renders pure-.NET <see cref="ApkVectorIcon"/> payloads (<c>DFV1</c>) extracted from Android
/// <c>&lt;adaptive-icon&gt;</c> and <c>&lt;vector&gt;</c> drawables into crisp Avalonia
/// <see cref="DrawingImage"/> instances.
/// </summary>
public static class ApkVectorIconRenderer
{
    public static IImage? Render(ApkVectorIcon icon, int targetSize = 96)
    {
        if (icon is null)
        {
            return null;
        }

        try
        {
            var size = Math.Clamp(targetSize, 32, 256);
            var vw = icon.ViewportWidth > 0f ? icon.ViewportWidth : 108f;
            var vh = icon.ViewportHeight > 0f ? icon.ViewportHeight : 108f;

            var rootGroup = new DrawingGroup();

            // Invisible full-size bounds anchor so DrawingImage always reports an exact square Size.
            rootGroup.Children.Add(new GeometryDrawing
            {
                Brush = Brushes.Transparent,
                Geometry = new RectangleGeometry(new Rect(0, 0, size, size)),
            });

            var contentGroup = new DrawingGroup();

            if (icon.IsAdaptiveIcon)
            {
                // Android adaptive icons use a 108x108 canvas with the center 72x72 (18..90) visible safe zone.
                var insetX = vw * (18.0 / 108.0);
                var insetY = vh * (18.0 / 108.0);
                var safeW = vw - (2.0 * insetX);
                var safeH = vh - (2.0 * insetY);
                var scaleX = size / safeW;
                var scaleY = size / safeH;

                contentGroup.Transform = new MatrixTransform(
                    Matrix.CreateTranslation(-insetX, -insetY) * Matrix.CreateScale(scaleX, scaleY));

                rootGroup.ClipGeometry = new RectangleGeometry(
                    new Rect(0, 0, size, size),
                    radiusX: size * 0.22,
                    radiusY: size * 0.22);
            }
            else
            {
                var scale = Math.Min(size / vw, size / vh);
                var offsetX = (size - (vw * scale)) * 0.5;
                var offsetY = (size - (vh * scale)) * 0.5;

                contentGroup.Transform = new MatrixTransform(
                    Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY));
                rootGroup.ClipGeometry = new RectangleGeometry(new Rect(0, 0, size, size));
            }

            // 1. Optional adaptive-icon solid/gradient background
            if (icon.BackgroundGradient is not null)
            {
                var bgBrush = BuildGradientBrush(icon.BackgroundGradient, vw, vh, alpha: 1f);
                if (bgBrush is not null)
                {
                    contentGroup.Children.Add(new GeometryDrawing
                    {
                        Brush = bgBrush,
                        Geometry = new RectangleGeometry(new Rect(0, 0, vw, vh)),
                    });
                }
            }
            else if (icon.BackgroundColorArgb is { } bgArgb)
            {
                contentGroup.Children.Add(new GeometryDrawing
                {
                    Brush = new SolidColorBrush(Color.FromUInt32(bgArgb)),
                    Geometry = new RectangleGeometry(new Rect(0, 0, vw, vh)),
                });
            }

            // 2. Render ordered layers (background vector/shape, then foreground vector/raster)
            var rasterBitmaps = new List<Bitmap>();
            foreach (var layer in icon.Layers)
            {
                var layerDrawing = BuildLayerDrawing(layer, vw, vh, size, rasterBitmaps);
                if (layerDrawing is not null)
                {
                    contentGroup.Children.Add(layerDrawing);
                }
            }

            if (contentGroup.Children.Count == 0)
            {
                foreach (var bmp in rasterBitmaps)
                {
                    bmp.Dispose();
                }

                return null;
            }

            rootGroup.Children.Add(contentGroup);
            var drawingImage = new DrawingImage(rootGroup);
            return rasterBitmaps.Count > 0
                ? new DisposableCompositeImage(drawingImage, rasterBitmaps)
                : drawingImage;
        }
        catch
        {
            return null;
        }
    }

    private sealed class DisposableCompositeImage(DrawingImage inner, IReadOnlyList<Bitmap> bitmaps) : IImage, IDisposable
    {
        private int _disposed;

        public Size Size => inner.Size;

        public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                ((IImage)inner).Draw(context, sourceRect, destRect);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            foreach (var bmp in bitmaps)
            {
                bmp.Dispose();
            }
        }
    }

    private static Drawing? BuildLayerDrawing(
        ApkVectorLayer layer,
        double parentWidth,
        double parentHeight,
        int decodeWidth,
        List<Bitmap> rasterBitmaps)
    {
        var left = parentWidth * Math.Clamp(layer.InsetLeft, 0f, 0.45f);
        var top = parentHeight * Math.Clamp(layer.InsetTop, 0f, 0.45f);
        var right = parentWidth * Math.Clamp(layer.InsetRight, 0f, 0.45f);
        var bottom = parentHeight * Math.Clamp(layer.InsetBottom, 0f, 0.45f);
        var targetW = Math.Max(1.0, parentWidth - left - right);
        var targetH = Math.Max(1.0, parentHeight - top - bottom);

        if (layer.RasterBytes is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(layer.RasterBytes, writable: false);
                var bmp = Bitmap.DecodeToWidth(ms, Math.Clamp(decodeWidth, 32, 256), BitmapInterpolationMode.MediumQuality);
                rasterBitmaps.Add(bmp);
                return new ImageDrawing
                {
                    ImageSource = bmp,
                    Rect = new Rect(left, top, targetW, targetH),
                };
            }
            catch
            {
                return null;
            }
        }

        if (layer.SolidColorArgb is { } solidArgb)
        {
            return new GeometryDrawing
            {
                Brush = new SolidColorBrush(Color.FromUInt32(solidArgb)),
                Geometry = new RectangleGeometry(new Rect(left, top, targetW, targetH)),
            };
        }

        var lvw = layer.ViewportWidth > 0f ? layer.ViewportWidth : 108f;
        var lvh = layer.ViewportHeight > 0f ? layer.ViewportHeight : 108f;
        var groupDrawing = BuildGroupDrawing(layer.Root, lvw, lvh);
        if (groupDrawing is null)
        {
            return null;
        }

        var sx = targetW / lvw;
        var sy = targetH / lvh;
        if (Math.Abs(sx - 1.0) > 1e-4 || Math.Abs(sy - 1.0) > 1e-4 || Math.Abs(left) > 1e-4 || Math.Abs(top) > 1e-4)
        {
            var wrapper = new DrawingGroup
            {
                Transform = new MatrixTransform(Matrix.CreateScale(sx, sy) * Matrix.CreateTranslation(left, top)),
            };
            wrapper.Children.Add(groupDrawing);
            return wrapper;
        }

        return groupDrawing;
    }

    private static DrawingGroup? BuildGroupDrawing(ApkVectorGroup group, double viewportWidth, double viewportHeight)
    {
        var drawingGroup = new DrawingGroup();

        var hasTransform = Math.Abs(group.TranslateX) > 1e-4f
            || Math.Abs(group.TranslateY) > 1e-4f
            || Math.Abs(group.ScaleX - 1f) > 1e-4f
            || Math.Abs(group.ScaleY - 1f) > 1e-4f
            || Math.Abs(group.Rotation) > 1e-4f;

        if (hasTransform)
        {
            var matrix = Matrix.CreateTranslation(-group.PivotX, -group.PivotY)
                * Matrix.CreateScale(group.ScaleX, group.ScaleY)
                * Matrix.CreateRotation(group.Rotation * Math.PI / 180.0)
                * Matrix.CreateTranslation(group.PivotX + group.TranslateX, group.PivotY + group.TranslateY);
            drawingGroup.Transform = new MatrixTransform(matrix);
        }

        if (group.ClipPaths.Count > 0)
        {
            var clip = TryParsePathGeometry(group.ClipPaths[0], fillRuleEvenOdd: false);
            if (clip is not null)
            {
                drawingGroup.ClipGeometry = clip;
            }
        }

        foreach (var path in group.Paths)
        {
            var geo = TryParsePathGeometry(path.PathData, path.FillRuleEvenOdd);
            if (geo is null)
            {
                continue;
            }

            IBrush? fillBrush = null;
            if (path.FillGradient is not null)
            {
                fillBrush = BuildGradientBrush(path.FillGradient, viewportWidth, viewportHeight, path.FillAlpha);
            }
            else if (path.FillColorArgb is { } fillArgb)
            {
                fillBrush = new SolidColorBrush(Color.FromUInt32(fillArgb), Math.Clamp(path.FillAlpha, 0f, 1f));
            }

            Pen? strokePen = null;
            if (path.StrokeWidth > 0f && (path.StrokeGradient is not null || path.StrokeColorArgb is not null))
            {
                IBrush? strokeBrush = path.StrokeGradient is not null
                    ? BuildGradientBrush(path.StrokeGradient, viewportWidth, viewportHeight, path.StrokeAlpha)
                    : new SolidColorBrush(Color.FromUInt32(path.StrokeColorArgb!.Value), Math.Clamp(path.StrokeAlpha, 0f, 1f));

                if (strokeBrush is not null)
                {
                    strokePen = new Pen(
                        strokeBrush,
                        thickness: path.StrokeWidth,
                        lineCap: path.StrokeLineCap switch
                        {
                            1 => PenLineCap.Round,
                            2 => PenLineCap.Square,
                            _ => PenLineCap.Flat,
                        },
                        lineJoin: path.StrokeLineJoin switch
                        {
                            1 => PenLineJoin.Round,
                            2 => PenLineJoin.Bevel,
                            _ => PenLineJoin.Miter,
                        });
                }
            }

            if (fillBrush is null && strokePen is null)
            {
                continue;
            }

            drawingGroup.Children.Add(new GeometryDrawing
            {
                Geometry = geo,
                Brush = fillBrush,
                Pen = strokePen,
            });
        }

        foreach (var child in group.Children)
        {
            var childDrawing = BuildGroupDrawing(child, viewportWidth, viewportHeight);
            if (childDrawing is not null)
            {
                drawingGroup.Children.Add(childDrawing);
            }
        }

        return drawingGroup.Children.Count > 0 ? drawingGroup : null;
    }

    private static Geometry? TryParsePathGeometry(string pathData, bool fillRuleEvenOdd)
    {
        if (string.IsNullOrWhiteSpace(pathData))
        {
            return null;
        }

        try
        {
            var trimmed = pathData.Trim();
            var prefixed = (trimmed.StartsWith("F0", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("F1", StringComparison.OrdinalIgnoreCase))
                ? trimmed
                : (fillRuleEvenOdd ? "F0 " : "F1 ") + trimmed;
            return StreamGeometry.Parse(prefixed);
        }
        catch
        {
            return null;
        }
    }

    private static IBrush? BuildGradientBrush(ApkVectorGradient grad, double viewportWidth, double viewportHeight, float alpha)
    {
        if (grad.Stops.Count == 0)
        {
            return null;
        }

        var clampedAlpha = Math.Clamp(alpha, 0f, 1f);
        if (grad.Stops.Count == 1)
        {
            return new SolidColorBrush(Color.FromUInt32(grad.Stops[0].ColorArgb), clampedAlpha);
        }

        var stops = new GradientStops();
        foreach (var s in grad.Stops)
        {
            stops.Add(new GradientStop(Color.FromUInt32(s.ColorArgb), Math.Clamp(s.Offset, 0f, 1f)));
        }

        if (grad.GradientType == 1 && grad.Radius > 0f)
        {
            return new RadialGradientBrush
            {
                Center = new RelativePoint(grad.CenterX, grad.CenterY, RelativeUnit.Absolute),
                GradientOrigin = new RelativePoint(grad.CenterX, grad.CenterY, RelativeUnit.Absolute),
                RadiusX = new RelativeScalar(grad.Radius, RelativeUnit.Absolute),
                RadiusY = new RelativeScalar(grad.Radius, RelativeUnit.Absolute),
                GradientStops = stops,
                Opacity = clampedAlpha,
            };
        }

        var hasExplicitEndpoints = Math.Abs(grad.EndX - grad.StartX) > 1e-4f || Math.Abs(grad.EndY - grad.StartY) > 1e-4f;
        if (hasExplicitEndpoints)
        {
            return new LinearGradientBrush
            {
                StartPoint = new RelativePoint(grad.StartX, grad.StartY, RelativeUnit.Absolute),
                EndPoint = new RelativePoint(grad.EndX, grad.EndY, RelativeUnit.Absolute),
                GradientStops = stops,
                Opacity = clampedAlpha,
            };
        }

        // Shape-style angle gradient (Android angle: 0 = left-to-right, 90 = bottom-to-top)
        var angleRad = ((grad.AngleDegrees ?? 0f) * Math.PI) / 180.0;
        var dx = Math.Cos(angleRad) * (viewportWidth * 0.5);
        var dy = -Math.Sin(angleRad) * (viewportHeight * 0.5);
        var cx = viewportWidth * 0.5;
        var cy = viewportHeight * 0.5;

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(cx - dx, cy - dy, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(cx + dx, cy + dy, RelativeUnit.Absolute),
            GradientStops = stops,
            Opacity = clampedAlpha,
        };
    }
}
