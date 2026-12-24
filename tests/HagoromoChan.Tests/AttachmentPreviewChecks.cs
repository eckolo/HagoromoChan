using System.Buffers.Binary;
using HagoromoChan.Contracts;

internal static class AttachmentPreviewChecks
{
    public static void HeadersAndBudget()
    {
        var png = Convert.FromHexString("89504E470D0A1A0A0000000D494844520000001000000020080600000000000000");
        Check(AttachmentPreviewPolicy.TryGetSize("test.PNG", png, out var w, out var h) && w == 16 && h == 32);
        Check(!AttachmentPreviewPolicy.TryGetSize("test.jpg", png, out _, out _));
        Check(!AttachmentPreviewPolicy.TryGetSize("test.svg", png, out _, out _));
        Check(!AttachmentPreviewPolicy.TryGetSize("test.png", png.AsSpan(0, 25), out _, out _));
        png[15] = (byte)'X';
        Check(!AttachmentPreviewPolicy.TryGetSize("test.png", png, out _, out _));
        png[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 8000);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 8000);
        Check(!AttachmentPreviewPolicy.TryGetSize("test.png", png, out _, out _));
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 2);
        Check(AttachmentPreviewPolicy.TryGetSize("test.png", png, out _, out _));
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 8193);
        Check(!AttachmentPreviewPolicy.TryGetSize("test.png", png, out _, out _));
        var jpeg = Convert.FromHexString("FFD8FFE000040000FFC2000B080010002001011100");
        Check(AttachmentPreviewPolicy.TryGetSize("test.JpEg", jpeg, out w, out h) && w == 32 && h == 16);
        Check(!AttachmentPreviewPolicy.TryGetSize("test.png", jpeg, out _, out _));
        Check(!AttachmentPreviewPolicy.TryGetSize("test.jpg", jpeg.AsSpan(0, jpeg.Length - 1), out _, out _));
        jpeg[5] = 0;
        Check(!AttachmentPreviewPolicy.TryGetSize("test.jpg", jpeg, out _, out _));
        Check(!AttachmentPreviewPolicy.IsCandidate("test.png", AttachmentPreviewPolicy.MaxInput + 1L));
    }

    private static void Check(bool value)
    {
        if (!value)
            throw new InvalidOperationException("Unexpected attachment preview header result.");
    }
}
