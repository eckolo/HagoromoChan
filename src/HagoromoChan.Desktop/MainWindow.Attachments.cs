using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using HagoromoChan.Contracts;
using Microsoft.Win32;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private bool _savingHistoryAttachment;

    private readonly Dictionary<ThreadDestination, List<string>> _attachmentDrafts = new();
    private IReadOnlyList<string> SelectedAttachments =>
        _attachmentDrafts.TryGetValue(_panels.DraftDestination, out var files) ? files : [];
    private readonly HashSet<ThreadDestination> _attachmentReselect = [];
    private bool AttachmentReselectionRequired => _attachmentReselect.Contains(_panels.DraftDestination);
    private bool CanSendAttachments => _status?.AttachmentReceiveProtocol == 1;

    private void ShowAttachmentMenu()
    {
        if (_pending is not null || _sending || _closing)
            return;
        var destination = _panels.DraftDestination;
        if (!_attachmentDrafts.TryGetValue(destination, out var files))
            _attachmentDrafts.Add(destination, files = []);
        var menu = new ContextMenu { PlacementTarget = _panels.AttachButton };
        var add = new MenuItem { Header = "ファイルを選ぶ…", IsEnabled = files.Count < 5 };
        add.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog
            {
                Title = "添付ファイルを選ぶ", Multiselect = true, CheckFileExists = true,
                DereferenceLinks = false, Filter = "すべてのファイル|*.*"
            };
            if (dialog.ShowDialog(this) != true)
                return;
            var combined = files.Concat(dialog.FileNames).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (combined.Length > 5)
            {
                ShowSendFeedback("添付は1発言につき5件までです。選択は変更していません。");
                return;
            }
            files.Clear();
            files.AddRange(combined);
            _attachmentReselect.Remove(destination);
            ShowSendFeedback(null);
            RefreshComposer();
        };
        menu.Items.Add(add);
        if (_attachmentReselect.Contains(destination))
        {
            var removeMissing = new MenuItem { Header = "添付なしにする" };
            removeMissing.Click += (_, _) =>
            {
                _attachmentReselect.Remove(destination);
                ShowSendFeedback(null);
                RefreshComposer();
            };
            menu.Items.Add(removeMissing);
        }
        foreach (var path in files)
        {
            var remove = new MenuItem { Header = "外す： " + Path.GetFileName(path) };
            remove.Click += (_, _) =>
            {
                files.Remove(path);
                ShowSendFeedback(null);
                RefreshComposer();
            };
            menu.Items.Add(remove);
        }
        menu.IsOpen = true;
    }

    private void RefreshAttachmentButton()
    {
        var files = SelectedAttachments;
        _panels.AttachButton.Visibility = CanSendAttachments || files.Count > 0 || AttachmentReselectionRequired || _pending?.AttachmentPreparation is not null
            ? Visibility.Visible : Visibility.Collapsed;
        _panels.AttachButton.IsEnabled = !_sending && _pending is null && !_closing;
        _panels.AttachButton.Content = files.Count > 0 ? $"添{files.Count}" : "添付";
        _panels.AttachButton.ToolTip = string.Join(Environment.NewLine,
            _pending?.AttachmentPreparation?.Files.Select(file => file.Name) ?? files.Select(path => Path.GetFileName(path)));
    }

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
