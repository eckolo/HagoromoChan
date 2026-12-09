using System.Buffers.Binary;

namespace HagoromoChan.Contracts;

public static class AttachmentPreviewPolicy
{
    public const int MaxInput = 10 * 1024 * 1024;
    public const int ThumbnailEdge = 512;
    private const int MaxEdge = 8192;
    private const long MaxPixels = 16_000_000;

    private enum Format { Other, Png, Jpeg }

    private static Format DetectName(string name) =>
        name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? Format.Png :
        name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ? Format.Jpeg : Format.Other;

    public static bool IsCandidate(string name, long length) =>
        length is > 0 and <= MaxInput && DetectName(name) != Format.Other;

    public static bool TryGetSize(string name, ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (!IsCandidate(name, bytes.Length))
            return false;
        if (DetectName(name) == Format.Png)
        {
            if (bytes.Length < 33 || !bytes[..8].SequenceEqual(
                    new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13 ||
                !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
                return false;
            width = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]);
            height = BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
        }
        else if (!ReadJpegSize(bytes, out width, out height))
            return false;
        return width is > 0 and <= MaxEdge && height is > 0 and <= MaxEdge &&
            (long)width * height <= MaxPixels;
    }

    private static bool ReadJpegSize(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8)
            return false;
        var offset = 2;
        while (offset < bytes.Length && bytes[offset++] == 0xff)
        {
            while (offset < bytes.Length && bytes[offset] == 0xff)
                offset++;
            if (offset >= bytes.Length)
                return false;
            var marker = bytes[offset++];
            if (marker is 0 or 1 or >= 0xd0 and <= 0xda ||
                bytes.Length - offset < 2)
                return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            if (length < 2 || length > bytes.Length - offset)
                return false;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (length < 11 || bytes[offset + 7] == 0 || length != 8 + 3 * bytes[offset + 7])
                    return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 3)..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]);
                return true;
            }
            offset += length;
        }
        return false;
    }
}
