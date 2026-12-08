using System.IO;
using System.Windows.Media.Imaging;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private async Task<BitmapSource?> LoadHistoryAttachmentPreview(string messageId, MessageAttachment file, Action unavailable)
    {
        if (_closing)
            return null;
        using var ioDeadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var timeout = TimeSpan.FromSeconds(3);
        ioDeadline.CancelAfter(timeout);
        async Task<BitmapSource?> ReadAndDecode()
        {
            var bytes = await _relay.ReadAttachmentAsync(messageId, file, ioDeadline.Token).ConfigureAwait(false);
            return await Task.Run(() => DecodePreview(file.Name, bytes), ioDeadline.Token).ConfigureAwait(false);
        }
        var work = ReadAndDecode();
        try { return await work.WaitAsync(timeout, _lifetime.Token); }
        catch (Exception error) when (IsPreviewError(error))
        {
            if (!_closing)
                unavailable();
            return null;
        }
        finally
        {
            // WIC cannot be interrupted mid-decode. Keep this slot occupied
            // until the worker has stopped, even after its deadline.
            if (!work.IsCompleted)
                try { await work; }
                catch (Exception error) when (IsPreviewError(error)) { }
        }
    }

    private static bool IsPreviewError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.Net.Http.HttpRequestException or OperationCanceledException or TimeoutException or
            NotSupportedException or ArgumentException or InvalidOperationException or
            FormatException or System.Runtime.InteropServices.COMException;

    private static BitmapSource? DecodePreview(string name, byte[] bytes)
    {
        if (!AttachmentPreviewPolicy.TryGetSize(name, bytes, out var width, out var height))
            return null;
        using var input = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = input;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (width >= height) image.DecodePixelWidth = Math.Min(width, AttachmentPreviewPolicy.ThumbnailEdge);
        else image.DecodePixelHeight = Math.Min(height, AttachmentPreviewPolicy.ThumbnailEdge);
        image.EndInit();
        if (Math.Max(image.PixelWidth, image.PixelHeight) > AttachmentPreviewPolicy.ThumbnailEdge ||
            image.IsDownloading || !image.CanFreeze)
            return null;
        image.Freeze();
        return image;
    }
}
