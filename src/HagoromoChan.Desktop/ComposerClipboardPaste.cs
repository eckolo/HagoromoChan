using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HagoromoChan.Desktop;

internal enum ComposerPasteKind { NativeText, Files, Image }

internal static class ComposerClipboardPaste
{
    internal static ComposerPasteKind Kind(IDataObject? data)
    {
        if (data is null)
            return ComposerPasteKind.NativeText;
        if (data.GetDataPresent(DataFormats.FileDrop, autoConvert: false))
            return ComposerPasteKind.Files;
        if (data.GetDataPresent(DataFormats.UnicodeText, autoConvert: false)
            || data.GetDataPresent(DataFormats.Text, autoConvert: false)
            || data.GetDataPresent(DataFormats.OemText, autoConvert: false)
            || data.GetDataPresent(DataFormats.Html, autoConvert: false)
            || data.GetDataPresent(DataFormats.Rtf, autoConvert: false))
            return ComposerPasteKind.NativeText;
        return data.GetDataPresent(DataFormats.Bitmap, autoConvert: true)
            ? ComposerPasteKind.Image : ComposerPasteKind.NativeText;
    }

    internal static void Bind(TextBox editor, Action<IDataObject, ComposerPasteKind> attach,
        Action clipboardUnavailable, Func<IDataObject?>? readClipboard = null)
    {
        readClipboard ??= Clipboard.GetDataObject;
        CommandManager.AddPreviewCanExecuteHandler(editor, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste || editor.IsReadOnly || !editor.IsEnabled)
                return;
            try
            {
                if (Kind(readClipboard()) == ComposerPasteKind.NativeText)
                    return; // Leave the existing WPF text command untouched.
                e.CanExecute = true;
                e.Handled = true;
            }
            catch (ExternalException) { } // Another app may temporarily lock the clipboard.
        });
        CommandManager.AddPreviewExecutedHandler(editor, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste || editor.IsReadOnly || !editor.IsEnabled)
                return;
            IDataObject? data;
            ComposerPasteKind kind;
            try
            {
                data = readClipboard();
                kind = Kind(data);
            }
            catch (ExternalException)
            {
                e.Handled = true;
                clipboardUnavailable();
                return;
            }
            if (data is null || kind == ComposerPasteKind.NativeText)
                return;
            e.Handled = true;
            attach(data, kind);
        });
    }
}
