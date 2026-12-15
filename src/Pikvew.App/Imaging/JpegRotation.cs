using System.Runtime.InteropServices;
using ImageMagick;

namespace Pikvew.App.Imaging;

// Values match TJXOP in turbojpeg.h.
internal enum JpegOp { None, FlipX, FlipY, Transpose, Transverse, Clockwise, Half, Counterclockwise }

internal sealed record JpegRotation(int Width, int Height, int TrimRight, int TrimBottom, int Orientation)
{
    private static readonly JpegOp[] Operations = [JpegOp.None, JpegOp.None, JpegOp.FlipX, JpegOp.Half,
        JpegOp.FlipY, JpegOp.Transpose, JpegOp.Clockwise, JpegOp.Transverse, JpegOp.Counterclockwise];
    private static readonly int[] Clockwise = [6, 6, 7, 8, 5, 2, 3, 4, 1];
    private JpegOp Operation => Operations[Orientation];
    public bool Perfect => TrimRight == 0 && TrimBottom == 0;
    public bool CanTrim => TrimRight < Width && TrimBottom < Height;

    public static JpegRotation Plan(byte[] data, int turns)
    {
        using var info = new MagickImage();
        info.Ping(data, new MagickReadSettings { Format = MagickFormat.Jpeg });
        var orientation = (int)info.Orientation;
        if (orientation is < 1 or > 8) orientation = 1;
        for (var i = 0; i < turns; i++) orientation = Clockwise[orientation];
        return ForOrientation(data, orientation);
    }

    internal byte[] TransformCoefficients(byte[] data) => TurboJpeg.Transform(data, Operation, false);

    internal static JpegRotation ForOrientation(byte[] data, int orientation)
    {
        var (w, h, sampling) = TurboJpeg.Header(data);
        ReadOnlySpan<int> widths = [8, 16, 16, 8, 8, 32, 8, 32, 16];
        ReadOnlySpan<int> heights = [8, 8, 16, 8, 16, 8, 32, 16, 32];
        if ((uint)sampling >= widths.Length) throw new NotSupportedException("Unsupported JPEG sampling.");
        var right = orientation is 2 or 3 or 7 or 8 ? w % widths[sampling] : 0;
        var bottom = orientation is 3 or 4 or 6 or 7 ? h % heights[sampling] : 0;
        return new(w, h, right, bottom, orientation);
    }

    public byte[] Apply(byte[] source, SaveMode mode, int quality)
    {
        var tagOnly = mode == SaveMode.Orientation;
        var trim = mode == SaveMode.Trim;
        if (trim && !CanTrim) throw new InvalidOperationException("Cropping would remove the whole image.");
        var pixels = mode switch
        {
            SaveMode.Orientation => source,
            SaveMode.Reencode => Encode(source, Orientation, quality),
            _ when Operation == JpegOp.None => source,
            _ => TurboJpeg.Transform(source, Operation, trim)
        };
        var w = Width - (trim ? TrimRight : 0);
        var h = Height - (trim ? TrimBottom : 0);
        if (!tagOnly && Orientation >= 5) (w, h) = (h, w);
        return JpegMetadata.Rewrite(source, pixels, tagOnly ? Orientation : 1, w, h, Orientation, trim ? this : null);
    }

    internal static byte[] Encode(byte[] source, int orientation, int quality, JpegRotation? crop = null)
    {
        using var image = new MagickImage(source, new MagickReadSettings { Format = MagickFormat.Jpeg });
        if (crop is not null)
        {
            var w = Math.Max(1, (uint)((long)image.Width * (crop.Width - crop.TrimRight) / crop.Width));
            var h = Math.Max(1, (uint)((long)image.Height * (crop.Height - crop.TrimBottom) / crop.Height));
            image.Crop(new MagickGeometry(0, 0, w, h));
            image.ResetPage();
        }
        image.Orientation = (ImageMagick.Orientation)orientation;
        image.AutoOrient();
        image.Strip();
        image.Quality = checked((uint)quality);
        image.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", "4:4:4");
        return image.ToByteArray(MagickFormat.Jpeg);
    }
}

internal static class TurboJpeg
{
    [StructLayout(LayoutKind.Sequential)]
    private struct TransformOptions
    {
        public int X, Y, Width, Height;
        public JpegOp Operation;
        public int Options;
        public nint Data, Filter;
    }

    [DllImport("turbojpeg")] private static extern nint tjInitTransform();
    [DllImport("turbojpeg")] private static extern int tjDestroy(nint handle);
    [DllImport("turbojpeg")] private static extern void tjFree(nint buffer);
    [DllImport("turbojpeg")] private static extern nint tjGetErrorStr2(nint handle);
    [DllImport("turbojpeg")] private static extern int tjDecompressHeader3(nint handle, byte[] input, int length,
        out int width, out int height, out int sampling, out int color);
    [DllImport("turbojpeg")] private static extern int tjTransform(nint handle, byte[] input, int length,
        int count, ref nint output, ref uint size, ref TransformOptions options, int flags);

    private static Exception Error(nint handle) => new InvalidDataException(Marshal.PtrToStringAnsi(tjGetErrorStr2(handle)));

    public static (int Width, int Height, int Sampling) Header(byte[] input)
    {
        var handle = tjInitTransform();
        if (handle == 0) throw Error(handle);
        try
        {
            if (tjDecompressHeader3(handle, input, input.Length, out var w, out var h, out var sampling, out _) != 0)
                throw Error(handle);
            return (w, h, sampling);
        }
        finally { tjDestroy(handle); }
    }

    public static byte[] Transform(byte[] input, JpegOp op, bool trim)
    {
        var handle = tjInitTransform();
        if (handle == 0) throw Error(handle);
        nint output = 0;
        uint size = 0;
        try
        {
            const int perfect = 1, trimEdges = 2, copyNoMarkers = 64;
            var options = new TransformOptions { Operation = op, Options = copyNoMarkers | (trim ? trimEdges : perfect) };
            if (tjTransform(handle, input, input.Length, 1, ref output, ref size, ref options, 0) != 0)
                throw Error(handle);
            var result = new byte[checked((int)size)];
            Marshal.Copy(output, result, 0, result.Length);
            return result;
        }
        finally { if (output != 0) tjFree(output); tjDestroy(handle); }
    }
}
