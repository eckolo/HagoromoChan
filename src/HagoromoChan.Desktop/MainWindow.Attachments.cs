using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

    private const int MaxDraftAttachments = 5;
    private bool CanEditAttachmentDraft => !_sending && _pending is null && !_closing;
    private bool CanAddAttachment => CanEditAttachmentDraft && CanSendAttachments;

    private void WireAttachmentInput()
    {
        _panels.AttachButton.Click += (_, _) => PickAttachmentFiles();
        _panels.DraftAttachmentRemovalRequested += index =>
        {
            var destination = _panels.DraftDestination;
            var files = SelectedAttachments;
            if (index >= 0 && index < files.Count)
                RemoveDraftAttachment(destination, files[index]);
        };
        _panels.AttachButton.PreviewMouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ShowAttachmentMenu();
        };
        _panels.AttachButton.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Apps && !(e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
                return;
            e.Handled = true;
            ShowAttachmentMenu();
        };
        var target = _panels.AttachmentDropTarget;
        target.AllowDrop = true;
        target.PreviewDragEnter += EvaluateAttachmentDrop;
        target.PreviewDragOver += EvaluateAttachmentDrop;
        target.PreviewDrop += DropAttachmentFiles;
    }

    private void PickAttachmentFiles()
    {
        if (!CanAddAttachment)
            return;
        var destination = _panels.DraftDestination;
        var dialog = new OpenFileDialog
        {
            Title = "添付ファイルを選ぶ", Multiselect = true, CheckFileExists = true,
            DereferenceLinks = false, Filter = "すべてのファイル|*.*"
        };
        if (dialog.ShowDialog(this) == true)
            AddAttachmentFiles(destination, dialog.FileNames);
    }

    private void EvaluateAttachmentDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false))
            return; // Keep the editor's usual text drag behavior.
        e.Handled = true;
        e.Effects = CanAddAttachment && (e.AllowedEffects & DragDropEffects.Copy) != 0
            ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void DropAttachmentFiles(object sender, DragEventArgs e)
    {
        EvaluateAttachmentDrop(sender, e);
        if (!e.Handled || e.Effects != DragDropEffects.Copy)
            return;
        if (e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] files)
            AddAttachmentFiles(_panels.DraftDestination, files);
    }

    private void AddAttachmentFiles(ThreadDestination destination, IReadOnlyList<string> added)
    {
        if (!CanAddAttachment || _panels.DraftDestination != destination)
            return;
        var existing = _attachmentDrafts.TryGetValue(destination, out var list) ? list : [];
        if (!AttachmentDraftSelection.TryMerge(existing, added, MaxDraftAttachments, out var combined))
        {
            ShowSendFeedback("添付は1発言につき5件までです。選択は変更していません。");
            return;
        }
        if (combined.Count == 0)
            return;
        _attachmentDrafts[destination] = combined;
        _attachmentReselect.Remove(destination);
        ShowSendFeedback(null);
        RefreshComposer();
    }

    private void ShowAttachmentMenu()
    {
        if (!CanEditAttachmentDraft)
            return;
        var destination = _panels.DraftDestination;
        var files = _attachmentDrafts.TryGetValue(destination, out var list) ? list : [];
        var menu = new ContextMenu { PlacementTarget = _panels.AttachButton };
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
            remove.Click += (_, _) => RemoveDraftAttachment(destination, path);
            menu.Items.Add(remove);
        }
        if (menu.Items.Count > 0)
            menu.IsOpen = true;
    }

    private void RemoveDraftAttachment(ThreadDestination destination, string path)
    {
        if (!CanEditAttachmentDraft || _panels.DraftDestination != destination ||
            !_attachmentDrafts.TryGetValue(destination, out var files) || !files.Remove(path))
            return;
        if (files.Count == 0)
            _attachmentDrafts.Remove(destination);
        ShowSendFeedback(null);
        RefreshComposer();
    }

    private void RefreshAttachmentButton()
    {
        var files = SelectedAttachments;
        _panels.AttachButton.Visibility = CanSendAttachments || files.Count > 0 || AttachmentReselectionRequired || _pending?.AttachmentPreparation is not null
            ? Visibility.Visible : Visibility.Collapsed;
        _panels.AttachButton.IsEnabled = CanEditAttachmentDraft;
        var prepared = _pending is { AttachmentPreparation: { } preparation, Thread: { } destination }
            && destination == _panels.DraftDestination ? preparation.Files : null;
        var names = (prepared?.Select(file => file.Name)
            ?? files.Select(path => Path.GetFileName(path)!)).ToArray();
        _panels.SetDraftAttachmentNames(names, CanEditAttachmentDraft && prepared is null);
        _panels.AttachButton.ToolTip = string.Join(Environment.NewLine,
            new[] { "クリックまたはファイルをドロップして添付。一覧の × で個別に外せます。" }.Concat(names));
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
