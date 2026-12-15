using ImageMagick;

namespace Pikvew.App.Imaging;

public enum SaveMode { Lossless, Reencode, Trim, Orientation }

public interface IImageEdit
{
    byte[] Render();
    void Verify(byte[] result);
}

public sealed class RotationEdit : IImageEdit
{
    private readonly byte[] _source;
    private readonly ReadOnlyMemory<byte> _trailer;
    private readonly int _turns;
    private readonly JpegRotation? _jpeg;
    private readonly int _width, _height;
    public SaveMode Mode { get; set; }
    public int Quality { get; set; } = 100;
    public bool SeparateCopyOnly { get; }
    public bool NeedsChoice => _jpeg is { Perfect: false };
    public bool CanTrim => _jpeg?.CanTrim == true;
    public int TrimRight => _jpeg?.TrimRight ?? 0;
    public int TrimBottom => _jpeg?.TrimBottom ?? 0;

    public static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".png" or ".webp" or ".bmp";

    internal static bool SupportsData(MagickImage image)
    {
        return image.Format is MagickFormat.Png or MagickFormat.WebP or MagickFormat.Bmp or MagickFormat.Bmp3
            && image.Depth <= 8 && image.Orientation <= ImageMagick.Orientation.TopLeft;
    }

    public RotationEdit(byte[] source, int turns)
    {
        if (turns is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(turns));
        _source = source;
        _turns = turns;
        if (source is [0xff, 0xd8, ..])
        {
            var end = JpegMetadata.EndOfImage(source);
            _source = end == source.Length ? source : source[..end];
            SeparateCopyOnly = JpegMetadata.HasPictureIndex(_source);
            if (!SeparateCopyOnly) _trailer = source.AsMemory(end);
            _jpeg = JpegRotation.Plan(_source, turns);
            Mode = NeedsChoice ? SaveMode.Reencode : SaveMode.Lossless;
            (_width, _height) = (_jpeg.Width, _jpeg.Height);
            return;
        }
        using var info = new MagickImage();
        info.Ping(source);
        if (info.Format is not (MagickFormat.Png or MagickFormat.WebP or MagickFormat.Bmp or MagickFormat.Bmp3)
            || info.Depth > 8 || info.Orientation > ImageMagick.Orientation.TopLeft
            || info.Format == MagickFormat.Png && ImageLoader.HasPngAnimation(source)
            || info.Format == MagickFormat.WebP && ImageLoader.HasWebpAnimation(source))
            throw new NotSupportedException("This image can only be rotated for viewing.");
        (_width, _height) = ((int)info.Width, (int)info.Height);
    }

    public byte[] Render()
    {
        if (_jpeg is not null)
        {
            var primary = _jpeg.Apply(_source, Mode, Quality);
            return _trailer.IsEmpty ? primary : [.. primary, .. _trailer.Span];
        }
        using var image = new MagickImage(_source);
        image.Rotate(90 * _turns);
        image.ResetPage();
        if (image.Format == MagickFormat.WebP)
        {
            image.Settings.SetDefine(MagickFormat.WebP, "lossless", "true");
            image.Settings.SetDefine(MagickFormat.WebP, "exact", "true");
        }
        var result = image.ToByteArray();
        using var check = new MagickImage(result);
        if (!image.ToByteArray(MagickFormat.Rgba).AsSpan().SequenceEqual(check.ToByteArray(MagickFormat.Rgba)))
            throw new InvalidDataException("This format would lose pixel data. The file was not saved.");
        return result;
    }

    public void Verify(byte[] result)
    {
        using var image = new MagickImage(result);
        var w = _width - (Mode == SaveMode.Trim ? TrimRight : 0);
        var h = _height - (Mode == SaveMode.Trim ? TrimBottom : 0);
        var sideways = _jpeg is null ? _turns % 2 == 1 : _jpeg.Orientation >= 5;
        if (Mode != SaveMode.Orientation && sideways) (w, h) = (h, w);
        var expected = Mode == SaveMode.Orientation ? _jpeg!.Orientation : 1;
        if (image.Width != w || image.Height != h || Math.Max(1, (int)image.Orientation) != expected)
            throw new InvalidDataException("Saved image verification failed.");
    }
}

public static class ImageSave
{
    public static void Write(string destination, IImageEdit edit, byte[]? expectedOriginal = null)
    {
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, $".pikvew-{Guid.NewGuid():N}.tmp");
        try
        {
            var result = edit.Render();
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(result);
                stream.Flush(true);
            }
            var written = File.ReadAllBytes(temp);
            if (!written.AsSpan().SequenceEqual(result)) throw new IOException("Incomplete image write.");
            edit.Verify(written);
            if (expectedOriginal != null && !File.ReadAllBytes(destination).AsSpan().SequenceEqual(expectedOriginal))
                throw new IOException("The original file has changed. Open it again before saving.");
            File.Move(temp, destination, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
