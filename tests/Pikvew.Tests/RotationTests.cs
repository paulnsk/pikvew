using ImageMagick;
using Pikvew.App.Imaging;
using Xunit;

namespace Pikvew.Tests;

public sealed class RotationTests
{
    private static byte[] Photo(uint width, uint height, ushort orientation = 1)
    {
        using var image = new MagickImage(MagickColors.Red, width, height);
        using var patch = new MagickImage(MagickColors.Blue, 16, 16);
        image.Composite(patch, 0, 0, CompositeOperator.Copy);
        var profile = new ExifProfile();
        profile.SetValue(ExifTag.Make, "Test camera");
        profile.SetValue(ExifTag.Orientation, orientation);
        image.SetProfile(profile);
        image.Orientation = (Orientation)orientation;
        image.Quality = 90;
        image.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", "4:2:0");
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 1)]
    [InlineData(6, 1)]
    [InlineData(7, 1)]
    [InlineData(8, 1)]
    [InlineData(1, 2)]
    [InlineData(1, 3)]
    public void PhysicalRotationMatchesPhoneOrientation(ushort orientation, int turns)
    {
        var data = Photo(64, 48, orientation);
        var edit = new RotationEdit(data, turns);
        Assert.False(edit.NeedsChoice);
        var output = edit.Render();
        edit.Verify(output);
        using var expected = new MagickImage(data);
        expected.AutoOrient();
        expected.Rotate(90 * turns);
        using var actual = new MagickImage(output);
        Assert.Equal("Test camera", actual.GetExifProfile()!.GetValue(ExifTag.Make)!.Value);
        Assert.True(actual.Compare(expected, ErrorMetric.MeanAbsolute) < 0.01);
    }

    [Theory]
    [InlineData(SaveMode.Trim)]
    [InlineData(SaveMode.Reencode)]
    [InlineData(SaveMode.Orientation)]
    public void PartialBlocksHaveThreeExplicitOptions(SaveMode mode)
    {
        var data = Photo(64, 43);
        var edit = new RotationEdit(data, 1);
        Assert.True(edit.NeedsChoice);
        Assert.Equal(11, edit.TrimBottom);
        Assert.False(new RotationEdit(data, 3).NeedsChoice);
        edit.Mode = mode;
        var output = edit.Render();
        edit.Verify(output);
        using var actual = new MagickImage(output);
        Assert.Equal("Test camera", actual.GetExifProfile()!.GetValue(ExifTag.Make)!.Value);
        if (mode == SaveMode.Orientation)
        {
            using var before = new MagickImage(data);
            Assert.Equal(0d, before.Compare(actual, ErrorMetric.MeanAbsolute));
        }
        actual.AutoOrient();
        Assert.Equal(mode == SaveMode.Trim ? 32u : 43u, actual.Width);
        Assert.Equal(64u, actual.Height);
    }

    [Fact]
    public void MultiPictureExportProducesStandaloneJpegWithoutStaleIndex()
    {
        var main = Photo(64, 48);
        byte[] source = [255, 216, 255, 226, 0, 6, .. "MPF\0"u8, .. main.AsSpan(2), .. Photo(32, 16)];
        var edit = new RotationEdit(source, 1);
        Assert.True(edit.SeparateCopyOnly);
        var result = edit.Render();
        edit.Verify(result);
        Assert.Equal(-1, result.AsSpan().IndexOf("MPF\0"u8));
        using var image = new MagickImage(result);
        Assert.Equal(48u, image.Width);
    }

    [Fact]
    public async Task JpegTrailerDoesNotHideSaveOrLosePhoneData()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.jpg");
        byte[] trailer = [.. "extra data"u8, 255, 217];
        try
        {
            var bytes = Photo(64, 48).Concat(trailer).ToArray();
            await File.WriteAllBytesAsync(path, bytes);
            await using var document = await new ImageLoader().LoadAsync(path, default);
            Assert.True(document.CanSaveRotation);
            var edit = new RotationEdit(bytes, 1);
            var result = edit.Render();
            edit.Verify(result);
            Assert.True(result.AsSpan().EndsWith(trailer));
            if (Environment.GetEnvironmentVariable("PIKVEW_CHECK_LAST_JPEG") == "1")
            {
                var last = (string)Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Pikvew", "LastFile", "")!;
                var original = await File.ReadAllBytesAsync(last);
                await using var actual = await new ImageLoader().LoadAsync(last, default);
                Assert.True(actual.CanSaveRotation);
                foreach (var turns in new[] { 1, 2, 3 })
                {
                    var rotation = new RotationEdit(original, turns);
                    foreach (var mode in rotation.NeedsChoice ? new[] { SaveMode.Trim, SaveMode.Reencode, SaveMode.Orientation } : new[] { SaveMode.Lossless })
                    {
                        if (mode == SaveMode.Trim && !rotation.CanTrim) continue;
                        rotation.Mode = mode;
                        var output = rotation.Render();
                        rotation.Verify(output);
                        Assert.True(output.AsSpan().EndsWith(original.AsSpan(original.AsSpan().LastIndexOf(new byte[] { 255, 217 }) + 2)));
                    }
                }
            }
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmbeddedExifThumbnailIsPhysicallyRotated(bool fullExif)
    {
        using var main = new MagickImage(MagickColors.Red, 64, fullExif ? 47u : 48u);
        main.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", "4:2:0");
        var photo = main.ToByteArray(MagickFormat.Jpeg);
        var preview = Photo(32, 16);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[] { 255, 216, 255, 225 });
        var padding = fullExif ? ushort.MaxValue - 8 - 44 - preview.Length : 0;
        var size = 8 + 44 + padding + preview.Length;
        writer.Write((byte)(size >> 8));
        writer.Write((byte)size);
        writer.Write("Exif\0\0"u8);
        writer.Write("II"u8);
        writer.Write((ushort)42);
        writer.Write(8);
        writer.Write((ushort)0);
        writer.Write(14);
        writer.Write((ushort)2);
        foreach (var (tag, value) in new[] { (513, 44 + padding), (514, preview.Length) })
        {
            writer.Write((ushort)tag);
            writer.Write((ushort)4);
            writer.Write(1);
            writer.Write(value);
        }
        writer.Write(0);
        writer.Write(new byte[padding]);
        writer.Write(preview);
        writer.Write(photo.AsSpan(2));
        var edit = new RotationEdit(stream.ToArray(), 1);
        if (fullExif) edit.Mode = SaveMode.Trim;
        var result = edit.Render();
        edit.Verify(result);
        var tiff = result.AsSpan().IndexOf("Exif\0\0"u8) + 6;
        var start = BitConverter.ToInt32(result, tiff + 24);
        var length = BitConverter.ToInt32(result, tiff + 36);
        using var rotated = new MagickImage(result.AsSpan(tiff + start, length).ToArray());
        Assert.Equal(fullExif ? 10u : 16u, rotated.Width);
        Assert.Equal(32u, rotated.Height);
    }

    [Fact]
    public void AddsExifToUntaggedImage()
    {
        using var photo = new MagickImage(MagickColors.Red, 43, 35);
        var edit = new RotationEdit(photo.ToByteArray(MagickFormat.Jpeg), 1) { Mode = SaveMode.Orientation };
        edit.Verify(edit.Render());
    }

    [Theory]
    [InlineData(MagickFormat.Png)]
    [InlineData(MagickFormat.WebP)]
    [InlineData(MagickFormat.Bmp)]
    public void StaticPixelsRoundTrip(MagickFormat format)
    {
        using var photo = new MagickImage(Photo(60, 42));
        photo.Strip();
        var edit = new RotationEdit(photo.ToByteArray(format), 3);
        var result = edit.Render();
        edit.Verify(result);
        using var image = new MagickImage(result);
        Assert.Equal(42u, image.Width);
    }

    [Fact]
    public void ChangedOriginalSurvivesFailedSave()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "photo.jpg");
        File.WriteAllText(path, "changed");
        var source = Photo(64, 48);
        var edit = new RotationEdit(source, 1);
        Assert.Throws<IOException>(() => ImageSave.Write(path, edit, source));
        Assert.Equal("changed", File.ReadAllText(path));
        Assert.Single(folder.GetFiles());
        ImageSave.Write(path, edit);
        edit.Verify(File.ReadAllBytes(path));
        folder.Delete(true);
    }
}
