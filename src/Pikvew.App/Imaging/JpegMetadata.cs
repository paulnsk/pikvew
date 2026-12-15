using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Pikvew.App.Imaging;

internal static class JpegMetadata
{
    // A thumbnail can have its own EOI and a motion photo can contain several more.
    // Skip length-delimited markers and entropy-coded data, including progressive scans.
    internal static int EndOfImage(ReadOnlySpan<byte> data)
    {
        var pos = 2;
        while (pos < data.Length)
        {
            var prefix = data[pos..].IndexOf((byte)255);
            if (prefix < 0) break;
            pos += prefix + 1;
            while (pos < data.Length && data[pos] == 255) pos++;
            if (pos == data.Length) break;
            var marker = data[pos++];
            if (marker == 0xd9) return pos;
            if (marker is 0 or 1 or >= 0xd0 and <= 0xd7) continue;
            if (pos + 2 > data.Length) break;
            int size = BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);
            if (size < 2 || size > data.Length - pos) break;
            pos += size;
        }
        throw new InvalidDataException("Incomplete JPEG scan.");
    }

    // Keep original application markers (ICC, EXIF, XMP, comments) even when the encoder strips them.
    private static IEnumerable<(int Marker, ArraySegment<byte> Bytes)> Segments(byte[] data)
    {
        for (var start = 2; start < data.Length;)
        {
            var pos = start;
            while (pos < data.Length && data[pos] != 255) pos++;
            if (pos == data.Length) break;
            pos++;
            while (data[pos] == 255) pos++;
            int marker = data[pos++];
            if (marker == 0xda) { yield return (marker, new(data, start, data.Length - start)); yield break; }
            int size = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
            if (size < 2) throw new InvalidDataException("Invalid JPEG segment length.");
            yield return (marker, new(data, pos - 2, size + 2));
            start = pos + size;
        }
        throw new InvalidDataException("Missing JPEG scan.");
    }

    internal static bool HasPictureIndex(byte[] data) => Segments(data).Any(s =>
        s.Marker == 0xe2 && s.Bytes.AsSpan(4).StartsWith("MPF\0"u8));

    private static bool Metadata(int marker) => marker is >= 0xe0 and <= 0xef or 0xfe;

    public static byte[] Rewrite(byte[] source, byte[] encoded, int tag, int width, int height, int physical, JpegRotation? crop)
    {
        using var output = new MemoryStream();
        output.Write(source, 0, 2);
        var hasExif = false;
        foreach (var (marker, segment) in Segments(source))
        {
            if (!Metadata(marker)) continue;
            var payload = segment.AsSpan(4);
            if (marker == 0xe1 && payload.StartsWith("Exif\0\0"u8))
            {
                hasExif = true;
                var tiff = new ExifEditor(payload[6..].ToArray());
                WriteExif(output, tiff.Update(tag, width, height, physical, crop));
            }
            else if (marker == 0xe1 && payload.StartsWith("http://ns.adobe.com/xap/1.0/\0"u8))
            {
                var xmp = Encoding.UTF8.GetString(payload);
                if (HasPictureIndex(source) && (xmp.Contains("GainMap") || xmp.Contains("Container:Directory"))) continue;
                var updated = Regex.Replace(xmp, @"(tiff:Orientation(?:\s*=\s*[""']|>))[1-8]", m => m.Groups[1].Value + tag);
                output.Write(segment.AsSpan(0, 4));
                output.Write(Encoding.UTF8.GetBytes(updated));
            }
            else if (marker == 0xe2 && payload.StartsWith("MPF\0"u8))
                continue; // Only the primary picture is exported to a separate standard JPEG.
            else output.Write(segment.AsSpan());
        }
        if (!hasExif && tag != 1)
        {
            var empty = new ExifEditor([73, 73, 42, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            WriteExif(output, empty.Update(tag, width, height, physical, crop));
        }
        foreach (var (marker, segment) in Segments(encoded))
            if (!Metadata(marker)) output.Write(segment.AsSpan());
        return output.ToArray();
    }

    private static void WriteExif(Stream output, byte[] tiff)
    {
        if (tiff.Length > ushort.MaxValue - 8)
            throw new InvalidDataException("The updated metadata exceeds the JPEG EXIF size limit.");
        var size = tiff.Length + 8;
        output.Write([255, 225, (byte)(size >> 8), (byte)size]);
        output.Write("Exif\0\0"u8);
        output.Write(tiff);
    }
}

// Patch TIFF fields in place so proprietary MakerNote offsets remain valid.
internal sealed class ExifEditor(byte[] bytes)
{
    private byte[] _data = bytes;
    private readonly bool _little = bytes[0] == 'I';
    private int Read(int pos, bool shortValue = false)
    {
        var span = _data.AsSpan(pos);
        if (shortValue) return _little ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span);
        return _little ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span);
    }
    private void Write(int pos, int value, bool shortValue = false)
    {
        var span = _data.AsSpan(pos);
        if (shortValue)
        {
            if (_little) BinaryPrimitives.WriteUInt16LittleEndian(span, checked((ushort)value));
            else BinaryPrimitives.WriteUInt16BigEndian(span, checked((ushort)value));
        }
        else if (_little) BinaryPrimitives.WriteInt32LittleEndian(span, value);
        else BinaryPrimitives.WriteInt32BigEndian(span, value);
    }
    private int End(int dir) => checked(dir + 2 + Read(dir, true) * 12);
    private int Entry(int dir, int tag)
    {
        if (dir == 0) return 0;
        var end = End(dir);
        for (var p = dir + 2; p < end; p += 12)
            if (Read(p, true) == tag) return p;
        return 0;
    }
    private int Value(int dir, int tag)
    {
        var p = Entry(dir, tag);
        return p == 0 ? 0 : Read(p + 8, Read(p + 2, true) == 3);
    }
    private void Set(int dir, int tag, int value)
    {
        var p = Entry(dir, tag);
        if (p == 0) return;
        var type = Read(p + 2, true);
        if (type is not (3 or 4) || Read(p + 4) != 1) throw new InvalidDataException("Invalid EXIF field.");
        Write(p + 8, value, type == 3);
    }

    private int AddOrientation(int dir, int tag, int pointer)
    {
        var end = End(dir);
        var insert = dir + 2;
        while (insert < end && Read(insert, true) < 274) insert += 12;
        var start = (_data.Length + 1) & ~1;
        Array.Resize(ref _data, checked(start + end - dir + 16));
        Array.Copy(_data, dir, _data, start, insert - dir);
        Write(start, Read(dir, true) + 1, true);
        var field = start + insert - dir;
        Write(field, 274, true);
        Write(field + 2, 3, true);
        Write(field + 4, 1);
        Write(field + 8, tag, true);
        Array.Copy(_data, insert, _data, field + 12, end + 4 - insert);
        Write(pointer, start);
        return start;
    }

    public byte[] Update(int tag, int width, int height, int physical, JpegRotation? crop)
    {
        if (Read(2, true) != 42) throw new InvalidDataException("Invalid EXIF header.");
        var main = Read(4);
        if (Entry(main, 274) == 0 && tag != 1) main = AddOrientation(main, tag, 4);
        Set(main, 274, tag);
        Set(main, 256, width);
        Set(main, 257, height);
        var exif = Value(main, 34665);
        Set(exif, 40962, width);
        Set(exif, 40963, height);
        var thumb = Read(End(main));
        var offset = Value(thumb, 513);
        var length = Value(thumb, 514);
        if (thumb != 0 && tag != 1 && Entry(thumb, 274) == 0)
            thumb = AddOrientation(thumb, tag, End(main));
        Set(thumb, 274, tag);
        if (offset > 0 && length > 0 && tag == 1 && physical != 1)
        {
            var original = _data.AsSpan(offset, length).ToArray();
            var plan = JpegRotation.ForOrientation(original, physical);
            var rotated = crop is null && plan.Perfect
                ? plan.TransformCoefficients(original)
                : JpegRotation.Encode(original, physical, 100, crop);
            // APP1 has a 16-bit length. Only the embedded preview may need a lower
            // quality to fit alongside MakerNotes and other camera metadata.
            const int maxTiff = ushort.MaxValue - 8;
            var atEnd = offset + length == _data.Length;
            var budget = atEnd ? maxTiff - offset : Math.Max(length, maxTiff - _data.Length);
            for (var quality = 95; rotated.Length > budget && quality >= 5; quality -= 5)
                rotated = JpegRotation.Encode(original, physical, quality, crop);
            if (rotated.Length > budget)
                throw new InvalidDataException("The rotated preview does not fit in the JPEG metadata.");
            if (rotated.Length > length && !atEnd)
            {
                Array.Clear(_data, offset, length);
                offset = _data.Length;
                Set(thumb, 513, offset);
            }
            if (offset + length == _data.Length || offset == _data.Length)
                Array.Resize(ref _data, offset + rotated.Length);
            else Array.Clear(_data, offset, length);
            rotated.CopyTo(_data, offset);
            Set(thumb, 514, rotated.Length);
            var (w, h, _) = TurboJpeg.Header(rotated);
            Set(thumb, 256, w);
            Set(thumb, 257, h);
        }
        return _data;
    }
}
