using System.Buffers.Binary;
using System.IO;
using PAPERLEAP.Domain;

namespace PAPERLEAP.Rendering.Images;

/// <summary>Zero-allocation binary header parser for PNG, JPEG, WebP, BMP, and GIF.</summary>
public static class FastImageHeaderReader
{
    public static bool IsWebP(ReadOnlySpan<byte> data) =>
        data.Length >= 12
        && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
        && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P';

    public static bool TryReadDimensions(ReadOnlySpan<byte> data, out PageSize size)
    {
        size = default;
        if (data.Length < 10) return false;

        // PNG: 89 50 4E 47 0D 0A 1A 0A + IHDR
        if (data.Length >= 24
            && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A
            && data[12] == (byte)'I' && data[13] == (byte)'H' && data[14] == (byte)'D' && data[15] == (byte)'R')
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
            var height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
            if (width > 0 && height > 0)
            {
                size = new PageSize(width, height);
                return true;
            }

            return false;
        }

        // JPEG: FF D8
        if (data[0] == 0xFF && data[1] == 0xD8)
        {
            return TryReadJpegSpan(data, out size);
        }

        // WebP: RIFF....WEBP
        if (IsWebP(data))
        {
            return TryReadWebPSpan(data, out size);
        }

        // BMP: BM
        if (data[0] == (byte)'B' && data[1] == (byte)'M' && data.Length >= 26)
        {
            var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(14, 4));
            if (headerSize == 12)
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2));
                var height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(20, 2));
                if (width > 0 && height > 0)
                {
                    size = new PageSize(width, height);
                    return true;
                }
            }
            else if (headerSize >= 40)
            {
                var width = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
                var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
                if (width > 0 && rawHeight != 0 && rawHeight != int.MinValue)
                {
                    size = new PageSize(width, Math.Abs(rawHeight));
                    return true;
                }
            }

            return false;
        }

        // GIF: GIF87a / GIF89a
        if (data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
            && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a')
        {
            var width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
            if (width > 0 && height > 0)
            {
                size = new PageSize(width, height);
                return true;
            }
        }

        return false;
    }

    public static bool TryReadDimensions(Stream stream, out PageSize size)
    {
        size = default;
        var startPosition = stream.CanSeek ? stream.Position : 0;
        try
        {
            Span<byte> header = stackalloc byte[32];
            var read = ReadAtLeast(stream, header);
            if (read < 10) return false;

            var prefix = header[..read];
            if (!(prefix[0] == 0xFF && prefix[1] == 0xD8))
            {
                return TryReadDimensions(prefix, out size);
            }

            return TryReadJpegStream(stream, prefix, startPosition, out size);
        }
        finally
        {
            if (stream.CanSeek)
            {
                stream.Position = startPosition;
            }
        }
    }

    public static bool TryReadDimensionsFromFile(string filePath, out PageSize size)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.SequentialScan);
        return TryReadDimensions(stream, out size);
    }

    private static bool TryReadJpegSpan(ReadOnlySpan<byte> data, out PageSize size)
    {
        size = default;
        var offset = 2;
        while (offset < data.Length)
        {
            while (offset < data.Length && data[offset] != 0xFF) offset++;
            while (offset < data.Length && data[offset] == 0xFF) offset++;
            if (offset >= data.Length) return false;

            var marker = data[offset++];
            if (marker is 0x00 or 0x01 or 0xD8 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (marker is 0xD9 or 0xDA) return false;
            if (offset + 2 > data.Length) return false;

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            if (segmentLength < 2) return false;

            if (IsSofMarker(marker))
            {
                if (offset + 7 > data.Length) return false;
                var height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 5, 2));
                if (width > 0 && height > 0)
                {
                    size = new PageSize(width, height);
                    return true;
                }

                return false;
            }

            offset += segmentLength;
        }

        return false;
    }

    private static bool TryReadJpegStream(Stream stream, ReadOnlySpan<byte> prefix, long startPosition, out PageSize size)
    {
        size = default;
        if (TryReadJpegSpan(prefix, out size)) return true;

        // Read a 4KB window first; covers most JPEGs in a single syscall without heap allocation.
        if (stream.CanSeek)
        {
            stream.Position = startPosition;
            Span<byte> window = stackalloc byte[4096];
            var windowRead = ReadAtLeast(stream, window);
            if (TryReadJpegSpan(window[..windowRead], out size)) return true;

            // Fall back to marker-by-marker stream seeking for JPEGs with large EXIF/ICC/XMP headers.
            stream.Position = startPosition + 2;
            Span<byte> seg = stackalloc byte[7];
            while (true)
            {
                var b = stream.ReadByte();
                if (b < 0) return false;
                if (b != 0xFF) continue;

                int marker;
                do
                {
                    marker = stream.ReadByte();
                    if (marker < 0) return false;
                }
                while (marker == 0xFF);

                if (marker is 0x00 or 0x01 or 0xD8 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    continue;
                }

                if (marker is 0xD9 or 0xDA) return false;

                if (ReadAtLeast(stream, seg[..2]) < 2) return false;
                var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(seg[..2]);
                if (segmentLength < 2) return false;

                if (IsSofMarker((byte)marker))
                {
                    if (ReadAtLeast(stream, seg[..5]) < 5) return false;
                    var height = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(1, 2));
                    var width = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(3, 2));
                    if (width > 0 && height > 0)
                    {
                        size = new PageSize(width, height);
                        return true;
                    }

                    return false;
                }

                var skip = segmentLength - 2;
                if (stream.Position + skip > stream.Length) return false;
                stream.Position += skip;
            }
        }

        // Non-seekable stream (e.g. forward-only Zip entry stream): scan bytes forward directly.
        // We already consumed prefix.Length bytes, so parse remaining markers starting from prefix[2..].
        Span<byte> buf = stackalloc byte[4096];
        prefix.CopyTo(buf);
        var buffered = prefix.Length;
        var pos = 2;

        bool Ensure(int needed, ref int count, ref int index, Span<byte> buffer)
        {
            if (index + needed <= count) return true;
            var remaining = count - index;
            if (remaining > 0 && index > 0)
            {
                buffer.Slice(index, remaining).CopyTo(buffer);
            }
            count = remaining;
            index = 0;
            while (count < needed)
            {
                var r = stream.Read(buffer[count..]);
                if (r <= 0) return false;
                count += r;
            }
            return true;
        }

        bool Skip(int bytesToSkip, ref int count, ref int index, Span<byte> buffer)
        {
            var available = count - index;
            if (bytesToSkip <= available)
            {
                index += bytesToSkip;
                return true;
            }

            bytesToSkip -= available;
            index = 0;
            count = 0;
            while (bytesToSkip > 0)
            {
                var toRead = Math.Min(bytesToSkip, buffer.Length);
                var r = stream.Read(buffer[..toRead]);
                if (r <= 0) return false;
                bytesToSkip -= r;
            }

            return true;
        }

        while (true)
        {
            if (!Ensure(1, ref buffered, ref pos, buf)) return false;
            if (buf[pos++] != 0xFF) continue;

            byte marker;
            do
            {
                if (!Ensure(1, ref buffered, ref pos, buf)) return false;
                marker = buf[pos++];
            }
            while (marker == 0xFF);

            if (marker is 0x00 or 0x01 or 0xD8 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (marker is 0xD9 or 0xDA) return false;
            if (!Ensure(2, ref buffered, ref pos, buf)) return false;
            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos, 2));
            pos += 2;
            if (segmentLength < 2) return false;

            if (IsSofMarker(marker))
            {
                if (!Ensure(5, ref buffered, ref pos, buf)) return false;
                var height = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos + 1, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos + 3, 2));
                if (width > 0 && height > 0)
                {
                    size = new PageSize(width, height);
                    return true;
                }

                return false;
            }

            if (!Skip(segmentLength - 2, ref buffered, ref pos, buf)) return false;
        }
    }

    private static bool TryReadWebPSpan(ReadOnlySpan<byte> data, out PageSize size)
    {
        size = default;
        if (data.Length < 30) return false;

        // VP8 (lossy)
        if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)' ')
        {
            if (data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
                var height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
                if (width > 0 && height > 0)
                {
                    size = new PageSize(width, height);
                    return true;
                }
            }

            return false;
        }

        // VP8L (lossless)
        if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'L')
        {
            if (data[20] == 0x2F && data.Length >= 25)
            {
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
                var width = (int)(bits & 0x3FFF) + 1;
                var height = (int)((bits >> 14) & 0x3FFF) + 1;
                if (width > 0 && height > 0)
                {
                    size = new PageSize(width, height);
                    return true;
                }
            }

            return false;
        }

        // VP8X (extended)
        if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'X')
        {
            var width = (data[24] | (data[25] << 8) | (data[26] << 16)) + 1;
            var height = (data[27] | (data[28] << 8) | (data[29] << 16)) + 1;
            if (width > 0 && height > 0)
            {
                size = new PageSize(width, height);
                return true;
            }
        }

        return false;
    }

    private static bool IsSofMarker(byte marker) =>
        marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);

    private static int ReadAtLeast(Stream stream, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = stream.Read(destination[total..]);
            if (read <= 0) break;
            total += read;
        }

        return total;
    }
}
