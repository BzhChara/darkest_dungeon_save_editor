using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

internal static class HeroArtwork
{
    // A missing texture must not remove a hero or cause another skin to be displayed.
    internal static BitmapSource? Image(string? path)
    {
        if (path is null || !File.Exists(path)) return null;
        try
        {
            using var input = File.OpenRead(path);
            var frame = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or
                                      FormatException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    internal sealed record PoseImage(BitmapSource Bitmap, Rect Bounds);

    internal static PoseImage? Render(HeroPoseFiles? pose, CancellationToken token)
    {
        if (pose == null) return null;
        try
        {
            if (Image(pose.Texture) is not { } texture || texture.PixelWidth < 2 || texture.PixelHeight < 2)
                return null;
            token.ThrowIfCancellationRequested();
            var parts = HeroPoseReader.Load(pose.Skeleton, pose.Atlas, new(texture.PixelWidth, texture.PixelHeight));
            if (parts.Length == 0) return null;
            var min = new Vector2(float.PositiveInfinity);
            var max = new Vector2(float.NegativeInfinity);
            foreach (var p in parts.SelectMany(part => part.Points))
            {
                min = Vector2.Min(min, p);
                max = Vector2.Max(max, p);
            }
            var size = max - min;
            if (size.X <= 0 || size.Y <= 0 || !float.IsFinite(size.X + size.Y)) return null;
            // Limit raster resolution independently of the hero's on-screen size.
            float scale = 1280 / Math.Max(size.X, size.Y);
            int width = (int)MathF.Ceiling(size.X * scale) + 2, height = (int)MathF.Ceiling(size.Y * scale) + 2;
            var bitmap = new FormatConvertedBitmap(texture, PixelFormats.Pbgra32, null, 0);
            int tw = bitmap.PixelWidth, th = bitmap.PixelHeight;
            var pixels = new byte[checked(tw * th * 4)];
            bitmap.CopyPixels(pixels, tw * 4, 0);
            var output = new byte[width * height * 4];
            var origin = new Vector2(min.X, max.Y);
            var factor = new Vector2(scale, -scale);
            long work = 0;
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                var points = part.Points.Select(p => (p - origin) * factor + Vector2.One).ToArray();
                var tint = new Vector4(part.Color.Z, part.Color.Y, part.Color.X, 1) * part.Color.W;
                for (int i = 0; i < part.Indices.Length; i += 3)
                {
                    int a = part.Indices[i], b = part.Indices[i + 1], c = part.Indices[i + 2];
                    var start = points[a];
                    var u = points[b] - start;
                    var v = points[c] - start;
                    float det = u.X * v.Y - u.Y * v.X;
                    if (MathF.Abs(det) < .00001f) continue;
                    var lo = Vector2.Min(start, Vector2.Min(points[b], points[c]));
                    var hi = Vector2.Max(start, Vector2.Max(points[b], points[c]));
                    work += (long)(hi.X - lo.X + 1) * (long)(hi.Y - lo.Y + 1);
                    if (work > 128_000_000) return null;
                    for (int y = (int)lo.Y; y <= hi.Y; ++y)
                    {
                        for (int x = (int)lo.X; x <= hi.X; ++x)
                        {
                            float dx = x + .5f - start.X, dy = y + .5f - start.Y;
                            float s = (dx * v.Y - dy * v.X) / det, t = (dy * u.X - dx * u.Y) / det;
                            if (s < 0 || t < 0 || s + t > 1) continue;
                            var uv = part.Texels[a] * (1 - s - t) + part.Texels[b] * s + part.Texels[c] * t;
                            var src = Sample(pixels, tw, th, uv) * tint;
                            if (src.W == 0) continue;
                            var dest = 4 * (y * width + x);
                            var value = src + Read(output, dest) * (1 - src.W / 255f);
                            for (int k = 0; k < 4; ++k) output[dest + k] = (byte)Math.Clamp(value[k] + .5f, 0, 255);
                        }
                    }
                }
            }
            // Trim the bitmap, retaining its position relative to the skeleton origin.
            int left = width, right = -1, top = height, bottom = -1;
            for (int y = 0; y < height; ++y)
                for (int x = 0; x < width; ++x)
                    if (output[(y * width + x) * 4 + 3] > 10)
                    {
                        left = Math.Min(left, x); right = Math.Max(right, x);
                        top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                    }
            if (right < left) return null;
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, output, width * 4);
            var crop = new CroppedBitmap(image, new Int32Rect(left, top, right - left + 1, bottom - top + 1));
            crop.Freeze();
            // Undo the one-pixel raster padding, scale and Y flip from above.
            var bounds = new Rect(min.X + (left - 1) / scale, -max.Y + (top - 1) / scale,
                crop.PixelWidth / scale, crop.PixelHeight / scale);
            return new PoseImage(crop, bounds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or FormatException or OverflowException or IndexOutOfRangeException or
            InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static Vector4 Read(byte[] data, int index) =>
        new(data[index], data[index + 1], data[index + 2], data[index + 3]);

    private static Vector4 Sample(byte[] pixels, int w, int h, Vector2 p)
    {
        float x = Math.Clamp(p.X - .5f, 0, w - 1), y = Math.Clamp(p.Y - .5f, 0, h - 1);
        int ix = Math.Min((int)x, w - 2), iy = Math.Min((int)y, h - 2);
        int a = 4 * (iy * w + ix), b = a + 4 * w;
        return Vector4.Lerp(Vector4.Lerp(Read(pixels, a), Read(pixels, a + 4), x - ix),
            Vector4.Lerp(Read(pixels, b), Read(pixels, b + 4), x - ix), y - iy);
    }
}
