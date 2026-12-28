using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using HagoromoChan.Contracts;
using Microsoft.Win32;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private bool _savingHistoryAttachment;
    private string? _clipboardDraftDirectory;
    private const int MaxClipboardPixels = 16_000_000;

    private readonly Dictionary<ThreadDestination, List<string>> _attachmentDrafts = new();
    private IReadOnlyList<string> SelectedAttachments =>
        _attachmentDrafts.TryGetValue(_panels.DraftDestination, out var files) ? files : [];
    private readonly HashSet<ThreadDestination> _attachmentReselect = [];
    private bool AttachmentReselectionRequired => _attachmentReselect.Contains(_panels.DraftDestination);
    private bool CanSendAttachments => _status?.AttachmentReceiveProtocol == 1;

    private const int MaxDraftAttachments = 5;
    private bool CanEditAttachmentDraft => !_sending && _pending is null && !_closing && !_panels.DraftTargetsCloud;
    private bool CanAddAttachment => CanEditAttachmentDraft && CanSendAttachments;

    private void WireAttachmentInput()
    {
        ComposerClipboardPaste.Bind(MessageInput, PasteDraftAttachment,
            () => ShowSendFeedback("クリップボードを読み取れません。もう一度貼り付けてください。", "読込失敗", "貼付"));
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
        _panels.HoldComposerIdle(true);
        try
        {
            if (dialog.ShowDialog(this) == true)
            {
                _panels.RecordConversationInput();
                AddAttachmentFiles(destination, dialog.FileNames);
            }
        }
        finally { _panels.HoldComposerIdle(false); }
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
        {
            _panels.RecordConversationInput();
            AddAttachmentFiles(_panels.DraftDestination, files);
        }
    }

    private void PasteDraftAttachment(IDataObject data, ComposerPasteKind kind)
    {
        if (!CanEditAttachmentDraft)
            return;
        if (!CanSendAttachments)
        {
            ShowSendFeedback("現在の接続では添付できません。", "未対応", "添付");
            return;
        }
        var destination = _panels.DraftDestination;
        string? created = null;
        try
        {
            if (kind == ComposerPasteKind.Files)
            {
                if (data.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] files)
                    throw new InvalidDataException();
                // Match the picker: only actual files, never directories or path text.
                var valid = files.Where(path => Path.IsPathFullyQualified(path) && File.Exists(path)).ToArray();
                if (valid.Length == 0)
                    ShowSendFeedback("貼り付けられるファイルがありません。フォルダーは添付できません。", "対象なし", "添付");
                else
                    AddAttachmentFiles(destination, valid);
                return;
            }

            if (SelectedAttachments.Count >= MaxDraftAttachments)
            {
                ShowSendFeedback("添付は1発言につき5件までです。選択は変更していません。", "件数上限", "添付");
                return;
            }
            if (data.GetData(DataFormats.Bitmap, autoConvert: true) is not BitmapSource bitmap
                || bitmap.PixelWidth < 1 || bitmap.PixelHeight < 1)
                throw new InvalidDataException();
            if ((long)bitmap.PixelWidth * bitmap.PixelHeight > MaxClipboardPixels)
            {
                ShowSendFeedback("貼り付ける画像は1,600万画素までです。大きい画像はファイルとして添付してください。", "画素数上限", "画像");
                return;
            }

            var folder = _clipboardDraftDirectory ??=
                Directory.CreateTempSubdirectory("HagoromoChan-clipboard-").FullName;
            var name = $"クリップボード画像-{Guid.NewGuid():N}.png";
            var path = Path.Combine(folder, name);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = path;
                encoder.Save(output);
                if (output.Length > RelayClient.MaxAttachmentFileBytes)
                {
                    ShowSendFeedback("添付は1件10 MiBまでです。", "容量上限", "添付");
                    return;
                }
            }

            AddAttachmentFiles(destination, [path]);
            if (SelectedAttachments.Contains(path))
                created = null; // Owned by the draft until removal, send or close.
        }
        catch (Exception error) when (error is ExternalException or IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            ShowSendFeedback("クリップボードの添付を追加できませんでした。", "追加失敗", "添付");
        }
        finally
        {
            if (created is not null)
                DeleteClipboardDraftFile(created);
        }
    }

    private void DeleteClipboardDraftFile(string path)
    {
        if (_clipboardDraftDirectory is null ||
            !string.Equals(Path.GetDirectoryName(path), _clipboardDraftDirectory, StringComparison.OrdinalIgnoreCase))
            return; // Never delete a file selected by the user.
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ClearClipboardDraftFiles()
    {
        if (_clipboardDraftDirectory is null)
            return;
        try { Directory.Delete(_clipboardDraftDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void DiscardDraftAttachments(ThreadDestination destination)
    {
        if (_attachmentDrafts.Remove(destination, out var removed))
            foreach (var path in removed)
                DeleteClipboardDraftFile(path);
    }

    private void AddAttachmentFiles(ThreadDestination destination, IReadOnlyList<string> added)
    {
        if (!CanAddAttachment || _panels.DraftDestination != destination)
            return;
        var existing = _attachmentDrafts.TryGetValue(destination, out var list) ? list : [];
        if (!AttachmentDraftSelection.TryMerge(existing, added, MaxDraftAttachments, out var combined))
        {
            ShowSendFeedback("添付は1発言につき5件までです。選択は変更していません。", "件数上限", "添付");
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
                _panels.RecordConversationInput();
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
        {
            _panels.HoldComposerIdle(true);
            menu.Closed += (_, _) => _panels.HoldComposerIdle(false);
            menu.IsOpen = true;
        }
    }

    private void RemoveDraftAttachment(ThreadDestination destination, string path)
    {
        if (!CanEditAttachmentDraft || _panels.DraftDestination != destination ||
            !_attachmentDrafts.TryGetValue(destination, out var files) || !files.Remove(path))
            return;
        _panels.RecordConversationInput();
        DeleteClipboardDraftFile(path);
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
            new[] { "クリック、ファイルのドロップ、入力欄へのファイル・画像の貼り付けで添付。一覧の × で個別に外せます。" }.Concat(names));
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
