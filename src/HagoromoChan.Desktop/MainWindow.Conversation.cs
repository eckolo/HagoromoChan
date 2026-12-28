using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow : Window
{
    private string? _sendFeedback;
    private string? _sendFeedbackState;
    private string _sendFeedbackLabel = "送信";
    private ConnectionStatusNotice? _sendStatusNotice;
    private string? _connectionError;
    private DesktopPanels.SendPresentation? _sendPresentation;
    private string OversizeDraftFeedback(string text) =>
        _status?.BodyRetrievalProtocol == ConversationTextLimits.BodyRetrievalVersion
        ? "未送信：送信内容のJSONが1 MiBを超えています。下書きは全文保持しています。"
        : $"未送信：現在の接続の上限は {ConversationTextLimits.LegacyCodeUnitLimit:N0} UTF-16単位です。" +
          $"（下書き: {text.Length:N0}、全文保持）";

    private SendMessageRequest DescribeDraft(string requestId)
    {
        var destination = _panels.DraftDestination;
        var lastAssistant = destination.StartNew ? null : _messages.LastOrDefault(item =>
            item.Message.Role == "assistant" && item.Message.Thread?.ThreadId == destination.ThreadId);
        return new SendMessageRequest(requestId, _panels.DraftText, lastAssistant?.Message.Id) { Thread = destination };
    }

    private bool DraftFitsConnection() => !ConversationTextLimits.ExceedsLegacyLimit(_panels.DraftText) ||
        (_status?.BodyRetrievalProtocol == ConversationTextLimits.BodyRetrievalVersion &&
         ConversationTextLimits.CanSend(DescribeDraft("00000000-0000-0000-0000-000000000001"), _status));

    private async Task RestorePendingAsync()
    {
        try
        {
            _pending = await _pendingStore.LoadAsync(_lifetime.Token);
            _storageBlocked = false;
            if (_pending is not null)
            {
                _panels.RestoreDraft(_pending.Thread ?? new ThreadDestination(true, null), _pending.Text);
                ShowSendFeedback("前回の送信結果を確認しています。未受理の場合は再試行できます。", "受付未確認");
            }
            else
            {
                ShowSendFeedback(null);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _storageBlocked = true;
            ShowSendFeedback("未確認のメッセージを読み込めません。「読込を再試行」で再確認してください。" +
                Environment.NewLine + error.Message, "記録読込失敗");
        }

        RefreshComposer();
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ReadRuntimeSnapshot();
            RefreshStatus();
            try
            {
                await _relayGate.WaitAsync(cancellationToken);
                try
                {
                    var status = await _relay.GetStatusAsync(cancellationToken);
                    ShowStatus(status);
                    await ReadMessagesAsync(cancellationToken);
                    await ReadThreadChangesAsync(cancellationToken);
                }
                finally
                {
                    _relayGate.Release();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (IsRecoverable(error))
            {
                _connectionProblem = true;
                // Keep the last negotiated capabilities for sending, but
                // do not project its counts or subscription as current.
                ShowConnectionError(DescribeError(error));
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    private async Task ReadMessagesAsync(CancellationToken cancellationToken)
    {
        var firstCompleteRead = !_historyLoaded;
        MessagePage page;
        do
        {
            page = await _relay.GetMessagesAsync(_cursor, cancellationToken);
            if (page.Messages is null || page.NextCursor < _cursor
                || (page.HasMore && page.NextCursor <= _cursor))
            {
                throw new InvalidDataException("会話の続きの位置を読み取れません。");
            }

            foreach (var message in page.Messages)
            {
                AddMessage(message);
                if (MatchesPending(message))
                {
                    _pendingAccepted = true;
                }
            }

            // Only a complete history page advances the cursor. A POST result may arrive out of order.
            _cursor = page.NextCursor;
        }
        while (page.HasMore);

        _historyLoaded = true;
        ObserveReplies(firstCompleteRead);

        if (_pendingAccepted && !_sending)
        {
            FinishAcceptedMessage();
        }

        RefreshComposer();
    }

    private async Task ReadThreadChangesAsync(CancellationToken cancellationToken)
    {
        var changed = false;
        Dictionary<string, MessageDisplay>? byId = null;
        while (await _relay.GetThreadChangesAsync(_threadCursor, cancellationToken) is { } page)
        {
            if (page.Changes is null || page.NextCursor < _threadCursor ||
                (page.HasMore && page.NextCursor <= _threadCursor))
                throw new InvalidDataException("スレッド変更の続きの位置を読み取れません。");
            var previous = _threadCursor;
            foreach (var move in page.Changes)
            {
                if (move.ChangeSequence <= previous || move.ChangeSequence > page.NextCursor ||
                    move.Thread is not { Position: > 0 } || move.OriginalThread is null)
                    throw new InvalidDataException("スレッド変更の順序または所属が無効です。");
                previous = move.ChangeSequence;
            }
            if (previous != page.NextCursor)
                throw new InvalidDataException("スレッド変更の末尾がカーソルと一致しません。");

            foreach (var move in page.Changes)
            {
                // A message committed after the main scan will already carry
                // its new membership when the next main page returns it.
                byId ??= _messages.ToDictionary(item => item.Message.Id, StringComparer.Ordinal);
                if (!byId.TryGetValue(move.MessageId, out var display)) continue;
                var current = display.Message;
                if (current.Thread != move.Thread || current.ThreadTitle != move.Title ||
                    current.OriginalThread != move.OriginalThread)
                {
                    display.Message = current with { Thread = move.Thread, ThreadTitle = move.Title,
                        OriginalThread = move.OriginalThread };
                    changed = true;
                }
            }
            _threadCursor = page.NextCursor;
            if (!page.HasMore) break;
        }
        // Membership changes never enter the append, unread, or reaction paths.
        if (changed) RefreshHistory();
    }

    private bool AddMessage(ChatMessage message)
    {
        if (!_seenSequences.Add(message.Sequence))
        {
            return false;
        }

        var index = 0;
        while (index < _messages.Count && _messages[index].Message.Sequence < message.Sequence)
        {
            index++;
        }

        _messages.Insert(index, new MessageDisplay(message));
        return true;
    }

    private bool MatchesPending(ChatMessage message) =>
        _pending is not null && message.Role == "user"
        && string.Equals(message.Id, _pending.RequestId, StringComparison.OrdinalIgnoreCase)
        && message.Text == _pending.Text && message.InReplyTo == _pending.InReplyTo
        && (message.Attachments ?? []).SequenceEqual(_pending.AttachmentPreparation?.Files ?? [])
        && MatchesSendDestination(_pending.Thread,
            message.OriginalThread is { } original ? original.Membership : message.Thread);

    private static bool MatchesSendDestination(ThreadDestination? destination, ThreadMembership? original) =>
        destination switch
        {
            null => original is null,
            { StartNew: true } => original is { Position: 1 },
            { ThreadId: { } id } => original?.ThreadId == id,
            _ => false
        };

    private async Task SendMessageAsync()
    {
        if (_sending || _imeComposing || _compositionJustEnded || _closing || _exitRequested || _controlRequest)
        {
            return;
        }

        if (_panels.DraftTargetsCloud)
        {
            if (_pending is null && !_storageBlocked) await SendCloudDraftAsync();
            return; // Never redirect a cloud input to the ordinary Dot pending request.
        }
        if (_storageBlocked)
        {
            _sending = true;
            RefreshComposer();
            try
            {
                await RestorePendingAsync();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            finally
            {
                _sending = false;
                RefreshComposer();
            }

            return;
        }

        if (_pending is null && (!_historyLoaded ||
            (string.IsNullOrWhiteSpace(_panels.DraftText) && SelectedAttachments.Count == 0)))
        {
            return;
        }

        if (_pending is null && (AttachmentReselectionRequired || !DraftFitsConnection() ||
            (SelectedAttachments.Count > 0 && !CanSendAttachments)))
        {
            ShowSendFeedback(null);
            return;
        }

        _sending = true;
        RefreshComposer();
        var firstAttempt = false;
        try
        {
            if (_pendingAccepted)
            {
                FinishAcceptedMessage();
                return;
            }

            if (_pending is null)
            {
                var request = DescribeDraft(Guid.NewGuid().ToString("D"));
                var presentation = _panels.CaptureSendPresentation();
                var selected = SelectedAttachments.ToArray();
                if (selected.Length != 0)
                {
                    // This staging operation does not send a message. Persist
                    // exact attachment IDs and the request before committing.
                    var prepared = await _relay.PrepareAttachmentsAsync(selected, _lifetime.Token);
                    request = request with { AttachmentPreparation = prepared };
                }

                // Persist the request ID and exact text before any network side effect.
                await _pendingStore.SaveAsync(request, _lifetime.Token);
                _pending = request;
                _sendPresentation = presentation;
                _reactionRequestId = request.RequestId;
                firstAttempt = true;
            }

            await _relayGate.WaitAsync(_lifetime.Token);
            try
            {
                if (!_pendingAccepted)
                {
                    var accepted = await _relay.SendMessageAsync(_pending, _lifetime.Token);
                    if (!MatchesPending(accepted))
                    {
                        throw new InvalidDataException("送信した内容と中継の受付結果が一致しません。");
                    }

                    AddMessage(accepted);
                    _pendingAccepted = true;
                }

                NotifyLocalAcceptance();
                FinishAcceptedMessage();
                // The regular polling loop remains responsible for authoritative queue counts.
            }
            finally
            {
                _relayGate.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsRecoverable(error))
        {
            // On the first attempt, these statuses are explicit rejection before
            // acceptance. Do not unlock an older, possibly accepted pending request.
            var expiredAttachment = _pending?.AttachmentPreparation is not null &&
                error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Gone };
            if (expiredAttachment || (firstAttempt && error is HttpRequestException { StatusCode:
                System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.RequestEntityTooLarge }))
            {
                try
                {
                    _pendingStore.Clear();
                    if (expiredAttachment && _pending?.Thread is { } destination && SelectedAttachments.Count == 0)
                        _attachmentReselect.Add(destination);
                    _pending = null;
                    _sendPresentation = null;
                    _reactions.Fail(Environment.TickCount64);
                    ShowSendFeedback((expiredAttachment
                        ? "未送信：添付の準備期限が切れました。添付メニューから選び直すか、添付なしにしてください。"
                        : "未送信：中継に拒否されました。下書きは全文残っています。") +
                        Environment.NewLine + DescribeError(error), expiredAttachment ? "添付期限切れ" : "未送信・拒否");
                    return;
                }
                catch (Exception clearError) when (clearError is IOException or UnauthorizedAccessException)
                {
                    // The pending identity remains authoritative until storage is reconciled.
                }
            }

            if (_pending is null || error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict })
                _reactions.Fail(Environment.TickCount64);
            var guidance = _pending is null
                ? "送信内容を保存できませんでした。入力を残したまま、もう一度送信できます。"
                : "送信結果を確認できません。「再試行」で同じメッセージの受付を確認します。";
            ShowSendFeedback(guidance + Environment.NewLine + DescribeError(error),
                _pending is null ? "保存失敗" : "受付未確認");
        }
        finally
        {
            _sending = false;
            RefreshComposer();
        }
    }

    private void FinishAcceptedMessage()
    {
        if (_pending is not { } accepted) return;
        var sentDestination = accepted.Thread ?? new ThreadDestination(true, null);
        var presentation = _sendPresentation;
        try
        {
            _pendingStore.Clear();
            _pending = null;
            _pendingAccepted = false;
            _sendPresentation = null;
            if (accepted.AttachmentPreparation is not null)
                DiscardDraftAttachments(sentDestination);
            _panels.ClearAcceptedDraft(sentDestination, accepted.Text);
            ShowSendFeedback(null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowSendFeedback("送信は受理されました。確認済みデータの整理を再試行してください。" +
                Environment.NewLine + error.Message, "受理済・整理未了");
            return;
        }

        // Both POST success and acceptance recovered by polling use the
        // same presentation path after the authoritative row is available.
        RefreshHistory();
        _panels.ShowAcceptedMessage(accepted.RequestId, presentation);
    }

    private void RefreshComposer()
    {
        MessageInput.IsReadOnly = _pending is not null || _sending || _storageBlocked ||
            (_panels.DraftTargetsCloud && CurrentCloudPending is not null);
        SendButton.Content = "➤";
        if (_pending is not null)
        {
            SendButton.Content = _pendingAccepted ? "確定を再試行" : "再試行";
        }

        if (_panels.DraftTargetsCloud && CurrentCloudPending is not null)
            SendButton.Content = "再試行";
        if (_storageBlocked)
        {
            SendButton.Content = "読込を再試行";
        }

        if (_sending)
        {
            SendButton.Content = "確認中…";
        }

        var sendDescription = _sending ? "送信受付を確認中"
            : _storageBlocked ? "未確認メッセージの読込を再試行"
            : _pendingAccepted ? "受付済みデータの整理を再試行"
            : _pending is not null ? "同じメッセージの送信受付を再確認"
            : _panels.DraftTargetsCloud && CurrentCloudPending is not null ? "同じメッセージの送信受付を再確認"
            : "送信（Ctrl+Enter）、Enterで改行";
        SendButton.ToolTip = sendDescription;
        System.Windows.Automation.AutomationProperties.SetName(SendButton, sendDescription);
        SendButton.IsEnabled = !_closing && !_exitRequested && !_controlRequest && !_sending &&
            (_panels.DraftTargetsCloud ? _pending is null && !_storageBlocked && CanSendCloudDraft :
                (_storageBlocked || _pending is not null ||
                (_historyLoaded && (!string.IsNullOrWhiteSpace(_panels.DraftText) || SelectedAttachments.Count > 0)
                && DraftFitsConnection() && !AttachmentReselectionRequired && (SelectedAttachments.Count == 0 || CanSendAttachments))));
        RefreshAttachmentButton();
        RefreshSendFeedback();
        if (_initialized)
        {
            _panels.RequestArrange();
            RefreshStatus();
        }
    }

    private void ShowStatus(RelayStatus status)
    {
        var capabilityChanged = _status?.BodyRetrievalProtocol != status.BodyRetrievalProtocol ||
            _status?.AttachmentReceiveProtocol != status.AttachmentReceiveProtocol;
        _status = status;
        _connectionProblem = false;
        _connectionError = status.LastError;
        if (capabilityChanged)
            RefreshComposer();
        RefreshStatus();
    }

    private void ShowConnectionError(string? message)
    {
        _connectionError = message;
        RefreshStatus();
    }

    private void ShowSendFeedback(string? message, string? state = null, string label = "送信")
    {
        _sendFeedback = message;
        _sendFeedbackState = state;
        _sendFeedbackLabel = label;
        RefreshSendFeedback();
        RefreshStatus();
    }

    private void RefreshSendFeedback()
    {
        // The selected external conversation uses the same input surface.
        // Its waiting/receipt/availability information belongs in the status
        // window, not an extra category-specific composer label.
        if(!CloudSendPresentation.UsesComposerFeedback(_panels.DraftTargetsCloud))
        {
            _sendStatusNotice = null;
            SendFeedbackText.Text="";
            SendFeedbackText.ToolTip=null;
            SendFeedbackText.Visibility=Visibility.Collapsed;
            return;
        }
        var draft = _panels.DraftText;
        var oversize = _pending is null && !DraftFitsConnection()
            ? OversizeDraftFeedback(draft) : null;
        var unavailableAttachment = _pending is null && SelectedAttachments.Count > 0 && !CanSendAttachments
            ? "未送信：現在の購読は添付に対応していません。本文と添付の下書きは残っています。" : null;
        var needsReselect = AttachmentReselectionRequired
            ? "未送信：添付メニューでファイルを選び直すか、添付なしにしてください。" : null;
        var message = oversize ?? needsReselect ?? unavailableAttachment ?? _sendFeedback;
        _sendStatusNotice = string.IsNullOrWhiteSpace(message) ? null : oversize is not null ? new("本文", "上限超過", message)
            : needsReselect is not null ? new("添付", "再選択", message)
            : unavailableAttachment is not null ? new("添付", "未対応", message)
            : new(_sendFeedbackLabel, _sendFeedbackState ?? "通知あり", message);
        SendFeedbackText.Text = message;
        SendFeedbackText.ToolTip = message;
        SendFeedbackText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool IsRecoverable(Exception error) =>
        error is HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException or OperationCanceledException;

    private static string DescribeError(Exception error) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException => "中継が起動しているか確認してください。",
        OperationCanceledException => "応答を待つ時間を超えました。接続は自動で再確認します。",
        HttpRequestException { StatusCode: null } => "中継に接続できません。起動スクリプトを実行してください。",
        _ => error.Message
    };

    private void BeginComposition()
    {
        _imeComposing = true;
        _panels.SetComposing(true);
    }

    private void EndComposition()
    {
        _imeComposing = false;
        _compositionJustEnded = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            _compositionJustEnded = false;
            if (!_imeComposing)
                _panels.SetComposing(false);
        }));
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e) => await SendMessageAsync();

    private async void RelayRetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_relayRetrying)
        {
            return;
        }

        _relayRetrying = true;
        RelayRetryButton.IsEnabled = false;
        try
        {
            await _relayGate.WaitAsync(_lifetime.Token);
            try
            {
                var status = await _relay.RetryDeliveryAsync(_lifetime.Token);
                ShowStatus(status);
            }
            finally
            {
                _relayGate.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsRecoverable(error))
        {
            ShowConnectionError("配信を再試行できませんでした。" + Environment.NewLine + DescribeError(error));
        }
        finally
        {
            _relayRetrying = false;
            RelayRetryButton.IsEnabled = true;
        }
    }

    private async void MessageInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_imeComposing || _compositionJustEnded)
                return; // Let the IME handle Escape before hiding the composer.
            e.Handled = true;
            ChangeConversationByUser(_panels.CloseComposer);
            return;
        }

        if (e.Key != Key.Return || Keyboard.Modifiers != ModifierKeys.Control
            || _imeComposing || _compositionJustEnded)
        {
            return;
        }

        e.Handled = true;
        await SendMessageAsync();
    }

    private void MessageInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _imeComposing = false;
        _panels.SetComposing(false);
    }

    private void RefreshHistory()
    {
        _panels.UpdateHistory(_messages.Select(item => item.Message).ToArray(), _preferences.UnreadIds);
        // The first complete read reconciles the persisted checkpoint before the pose follows it.
        if (_historyLoaded)
            _reactions.SetUnread(_panels.CombinedUnreadCount > 0, Environment.TickCount64);
    }

    private void ObserveReplies(bool firstCompleteRead)
    {
        var priorUnread = new HashSet<string>(_preferences.UnreadIds, StringComparer.Ordinal);
        var snapshot = _messages.Select(item => item.Message).ToArray();
        var changed = _preferences.Observe(snapshot, _cursor);
        NotifyLocalAcceptance();
        _reactions.Receive(_reactionInbox.ObserveCompletedRead(snapshot, _cursor), Environment.TickCount64);
        var newUnread = _preferences.UnreadIds.Any(id => !priorUnread.Contains(id));
        RefreshHistory();
        if (changed)
            SavePreferences();

        // Explicit dismissal suppresses status and existing unread notifications.
        // Only a genuinely new reply is allowed to reopen the conversation.
        if ((newUnread || (firstCompleteRead && !_compactSuppressed)) && !_panels.HistoryOpen)
        {
            var answer = _messages.Select(item => item.Message).FirstOrDefault(message =>
                message.Role == "assistant" && _preferences.UnreadIds.Contains(message.Id)
                && (!newUnread || !priorUnread.Contains(message.Id)));
            if (answer is not null)
            {
                _compactSuppressed = false;
                _panels.ShowMessage(answer.Id);
            }
        }
        RefreshStatus();
    }

    private void OpenUnread()
    {
        _compactSuppressed = false;
        ChangeConversationByUser(_panels.OpenUnread);
        RefreshStatus();
    }

    private void MarkRead(IReadOnlyList<string> ids)
    {
        var changed = false;
        foreach (var id in ids)
            changed |= _preferences.UnreadIds.Remove(id);
        if (!changed)
            return;
        SavePreferences();
        RefreshHistory();
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        if (!_initialized || _closing)
            return;
        EnsureCloudSendGeneration();
        var selectedNotices = SelectedSendStatusNotices();
        var notices = new List<ConnectionStatusNotice>();
        if (!string.IsNullOrWhiteSpace(_assetWarning)) notices.Add(new("表示素材", "警告あり", _assetWarning));
        if (!string.IsNullOrWhiteSpace(_preferencesWarning)) notices.Add(new("表示設定", "警告あり", _preferencesWarning));
        if (_sendStatusNotice is { } sendNotice) notices.Add(sendNotice);
        notices.AddRange(selectedNotices);
        if (CloudSendPresentation.ObservedConnectionNotice(_cloudSendSummary) is { } connectionNotice) notices.Add(connectionNotice);
        var summary = string.IsNullOrEmpty(_managedSession) ? ""
            : _runtime is null ? "管理状態: 未確認"
            : !_runtime.RelayReady ? "中継: 未準備"
            : !_runtime.TunnelReady ? "トンネル: 未準備／停止"
            : "";
        var runtimeProblem = _managedSession is not null &&
            (_runtime is null || !_runtime.RelayReady || !_runtime.TunnelReady);
        var runtimeDetails = DescribeRuntime(out var runtimeDisplay);
        var view = ConnectionStatusPresentation.Create(_status, _connectionProblem, _sending, _connectionError,
            "", _panels.CombinedUnreadCount,
            (!string.IsNullOrWhiteSpace(SendFeedbackText.Text) || selectedNotices.Count > 0) && !_panels.ComposerOpen,
            summary, runtimeDetails, runtimeProblem, _preferencesSaveBlocked,
            _cloudSyncStatus?.Summary, _cloudSyncStatus?.Details,
            CloudSendPresentation.ObservedConnectionActivity(_cloudSendSummary), notices: notices,
            runtimeDisplayDetails: runtimeDisplay, cloudDisplaySummary: _cloudSyncStatus?.DisplaySummary,
            cloudDisplayDetails: _cloudSyncStatus?.DisplayDetails);
        // A suppressed compact window still owns a current copy/detail
        // projection; suppression is a display choice, not stale state.
        _panels.ApplyConnectionStatus(view, _expandedStatus, _relayRetrying);
        var shouldShow = _expandedStatus || (!_compactSuppressed && view.ShouldShowCompact);
        _panels.SetVisible(_panels.Status, shouldShow);
        if (shouldShow)
            _panels.RequestArrange();
    }

    private void ToggleConnectionDetails()
    {
        _expandedStatus = !_expandedStatus;
        _compactSuppressed = false;
        ReadRuntimeSnapshot();
        RefreshStatus();
    }

    private void ReadRuntimeSnapshot()
    {
        _runtime = null;
        if (string.IsNullOrEmpty(_managedSession)) return;
        try
        {
            var snapshot = JsonSerializer.Deserialize<RuntimeSnapshot>(
                File.ReadAllText(System.IO.Path.Combine(_runtimeDirectory, RuntimeControl.StatusFile)));
            if (RuntimeControl.IsCurrentSnapshot(snapshot, _managedSession, DateTimeOffset.UtcNow))
                _runtime = snapshot;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private string DescribeRuntime(out string display)
    {
        if (string.IsNullOrEmpty(_managedSession))
        {
            display = "管理：対象外\n中継・Tunnel：未確認";
            return "個別開発起動（管理対象外）\nRelay・トンネルのプロセス状態は未確認";
        }
        if (_runtime is not { } state)
        {
            display = "管理：未確認";
            return "管理プロセスの状態を確認中";
        }
        var tunnel = state.TunnelState switch
        {
            "ready" => "準備完了",
            "starting" or "not-ready" => "接続準備中／未準備",
            "unconfigured" => "未設定",
            "blocked" => "重複起動のため停止",
            "failed" or "exited" => "異常終了／起動失敗",
            _ => "停止"
        };
        var phase = state.Phase switch
        {
            "starting" => "起動中", "stopping" => "終了中", "running" => "稼働中",
            _ => "停止／不明"
        };
        var subscription = _status is null || _connectionProblem ? "未確認"
            : _status.Subscribed ? "ローカル上有効" : "未購読／期限切れ";
        display = string.Join("\n", new[] {
            $"管理：{phase}", $"Desktop PID：{state.DesktopPid?.ToString() ?? "不明"}",
            $"Relay：{(state.RelayReady ? "応答あり" : "未準備")}", $"Relay PID：{state.RelayPid?.ToString() ?? "なし"}",
            $"Tunnel：{tunnel}", $"Tunnel PID：{state.TunnelPid?.ToString() ?? "なし"}",
            $"プロファイル：{state.Profile ?? "既定"}",
            state.SettingsBaseFile is null ? null : "共通設定：あり",
            state.SettingsProfileFile is null ? null : "差分設定：あり",
            "DB：パスあり", $"購読：{subscription}", "内部状態：未観測",
            string.IsNullOrWhiteSpace(state.Problem) ? null : "管理：障害あり"
        }.Where(line => !string.IsNullOrWhiteSpace(line)));
        return $"管理: {phase}\nDesktop: PID {state.DesktopPid?.ToString() ?? "不明"}\n"
            + $"Relay: {(state.RelayReady ? "応答あり" : "未準備")} (PID {state.RelayPid?.ToString() ?? "なし"})\n"
            + $"Tunnel: {tunnel} (PID {state.TunnelPid?.ToString() ?? "なし"})\n"
            + $"プロファイル: {state.Profile ?? "既定"}\n"
            + (state.SettingsBaseFile is null ? "" : $"共通設定: {state.SettingsBaseFile}\n")
            + (state.SettingsProfileFile is null ? "" : $"差分設定: {state.SettingsProfileFile}\n")
            + $"DB: {System.IO.Path.Combine(_runtimeDirectory, "conversations.db")}\n"
            + $"購読: {subscription}\nクラウド側の購読・Dot実行状態は別途確認"
            + (string.IsNullOrWhiteSpace(state.Problem) ? "" : "\n" + state.Problem);
    }

    private sealed class MessageDisplay(ChatMessage message)
    {
        public ChatMessage Message { get; set; } = message;
    }
}
