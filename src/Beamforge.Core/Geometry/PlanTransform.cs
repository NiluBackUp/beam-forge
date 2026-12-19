using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

/// <summary>
/// Single shared plan-image (px) &lt;-&gt; world (decimal ft) coordinate transform.
/// Mirrors wwwroot/transform.js and revit/Beamforge.extension/lib/beamforge/transform.py.
/// Never invents a silent origin (e.g. 60, 60) or scale default (e.g. 24 px/ft).
/// </summary>
public sealed class PlanTransform
{
    public double PixelsPerFoot { get; }
    public Point2D OriginPx { get; }
    public ImageBoundsPx? ImageSizePx { get; }
    public double RotationDeg { get; }
    public bool FlipY { get; }

    private readonly double _cos;
    private readonly double _sin;

    public PlanTransform(double pixelsPerFoot, Point2D originPx, ImageBoundsPx? imageSizePx = null, double rotationDeg = 0.0, bool flipY = false)
    {
        if (pixelsPerFoot <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(pixelsPerFoot), "pixelsPerFoot must be positive; silent defaults are disallowed.");
        PixelsPerFoot = pixelsPerFoot;
        OriginPx = originPx;
        ImageSizePx = imageSizePx;
        RotationDeg = rotationDeg;
        FlipY = flipY;
        var rad = rotationDeg * Math.PI / 180.0;
        _cos = Math.Cos(rad);
        _sin = Math.Sin(rad);
    }

    public static PlanTransform? FromScale(ScaleInfo? scale, bool flipY = false)
    {
        if (scale is null || scale.PixelsPerFoot <= 0.0 || scale.OriginPx is null)
            return null;
        return new PlanTransform(scale.PixelsPerFoot, scale.OriginPx, scale.ImageSizePx, scale.RotationDeg, flipY);
    }

    public Point2D ImageToWorld(double ix, double iy)
    {
        var dx = (ix - OriginPx.X) / PixelsPerFoot;
        var rawDy = (iy - OriginPx.Y) / PixelsPerFoot;
        var dy = FlipY ? -rawDy : rawDy;
        return new Point2D(
            dx * _cos + dy * _sin,
            -dx * _sin + dy * _cos);
    }

    public Point2D WorldToImage(double wx, double wy)
    {
        var rx = wx * _cos - wy * _sin;
        var ry = wx * _sin + wy * _cos;
        var dy = FlipY ? -ry : ry;
        return new Point2D(
            OriginPx.X + rx * PixelsPerFoot,
            OriginPx.Y + dy * PixelsPerFoot);
    }
}
