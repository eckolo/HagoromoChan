using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private bool _previewingAttachment;
    private WeakReference<Image>? _shownAttachmentPreview;

    private async void PreviewHistoryAttachment(string messageId, MessageAttachment file,
        Button button, Image target, TextBlock feedback)
    {
        if (_closing)
            return;
        if (target.Source is not null)
        {
            HidePreview(target);
            return;
        }
        if (_previewingAttachment)
        {
            feedback.Text = "ほかの画像を確認中です。";
            feedback.Visibility = Visibility.Visible;
            return;
        }
        if (_shownAttachmentPreview?.TryGetTarget(out var previous) == true)
            HidePreview(previous);
        _shownAttachmentPreview = null;

        _previewingAttachment = true;
        button.IsEnabled = false;
        feedback.Text = "画像を確認中…";
        feedback.Visibility = Visibility.Visible;
        using var ioDeadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var timeout = TimeSpan.FromSeconds(3);
        ioDeadline.CancelAfter(timeout);
        async Task<BitmapSource?> ReadAndDecode()
        {
            var bytes = await _relay.ReadAttachmentAsync(messageId, file, ioDeadline.Token).ConfigureAwait(false);
            return await Task.Run(() => DecodePreview(file.Name, bytes), ioDeadline.Token).ConfigureAwait(false);
        }
        var work = ReadAndDecode();
        try
        {
            var image = await work.WaitAsync(timeout, _lifetime.Token);
            if (image is not null && target.IsLoaded && !_closing)
            {
                target.Source = image;
                target.Visibility = Visibility.Visible;
                _shownAttachmentPreview = new(target);
                feedback.Visibility = Visibility.Collapsed;
            }
            else
                feedback.Text = "プレビューできません。ファイルは保存できます。";
        }
        catch (Exception error) when (IsPreviewError(error))
        {
            feedback.Text = "プレビューできません。ファイルは保存できます。";
        }
        finally
        {
            button.IsEnabled = true;
            // WIC is not cancellable. Never start another decode while a timed-out worker is alive.
            if (!work.IsCompletedSuccessfully)
                try { await work; }
                catch (Exception error) when (IsPreviewError(error)) { }
            _previewingAttachment = false;
        }
    }

    private static void HidePreview(Image image)
    {
        image.Source = null;
        image.Visibility = Visibility.Collapsed;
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
