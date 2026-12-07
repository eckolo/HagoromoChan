using System.IO;
using System.Net.Http;
using System.Windows;
using HagoromoChan.Contracts;
using Microsoft.Win32;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private bool _savingHistoryAttachment;

    private async void SaveHistoryAttachment(string messageId, MessageAttachment file)
    {
        if (_savingHistoryAttachment || _closing)
            return;
        // Metadata is display-only. Disallow overwrite and never open/run a file.
        var proposal = new string(file.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        var dialog = new SaveFileDialog
        {
            Title = "添付ファイルを保存",
            FileName = proposal,
            AddExtension = false,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;
        _savingHistoryAttachment = true;
        string? pending = null;
        try
        {
            if (File.Exists(dialog.FileName))
                throw new IOException("既存のファイルは上書きしません。別の保存名を選んでください。");
            var bytes = await _relay.ReadAttachmentAsync(messageId, file, _lifetime.Token);
            var temporary = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, "." + Guid.NewGuid().ToString("N") + ".partial");
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                pending = temporary;
                await output.WriteAsync(bytes, _lifetime.Token);
            }
            File.Move(temporary, dialog.FileName);
            pending = null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException)
        {
            MessageBox.Show(this, "添付ファイルを保存できませんでした。\n" + error.Message,
                "添付ファイル", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _savingHistoryAttachment = false;
            if (pending is not null)
                try { File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        }
    }
}
