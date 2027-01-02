using System.IO;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

internal sealed class RelayClient : IDisposable
{
    private readonly string _tokenPath;
    private readonly HttpClient _httpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    })
    {
        BaseAddress = new Uri("http://127.0.0.1:48732"),
        Timeout = TimeSpan.FromSeconds(10)
    };

    public RelayClient(string dataDirectory)
    {
        _tokenPath = Path.Combine(dataDirectory, "relay.token");
    }

    public async Task<CloudReadView?> GetCloudViewAsync(Guid? knownSession, long? knownRevision,
        CancellationToken cancellationToken, string[]? bookmarkIds = null)
    {
        var path = CloudReadHttp.Prefix + "/view";
        if (bookmarkIds is null && knownSession is { } session && knownRevision is { } revision)
            path += $"?sessionId={session:D}&revision={revision}";
        using var request = new HttpRequestMessage(bookmarkIds is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (bookmarkIds is not null)
            request.Content = JsonContent.Create(new CloudReadViewRequest(knownSession, knownRevision, bookmarkIds));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await ReadTokenAsync(cancellationToken).ConfigureAwait(false));
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (bookmarkIds is not null && response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound)
            return await GetCloudViewAsync(null, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            if (knownSession.HasValue && knownRevision.HasValue) return null;
            throw new InvalidDataException("クラウド会話の完全な認可状態を再取得できません。");
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CloudReadView>(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("クラウド履歴の応答が空です。");
    }

    // Explicit local context trial; never called by ordinary message polling.
    public async Task<AssistantContextLocalView?> GetAssistantContextViewAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AssistantContextHttp.Prefix + "/view");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await ReadTokenAsync(cancellationToken).ConfigureAwait(false));
        using var result = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (result.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
        result.EnsureSuccessStatusCode();
        const int maximumViewBytes = 16384;
        if (result.Content.Headers.ContentLength > maximumViewBytes) throw new InvalidDataException("Assistant state view is too large.");
        await using var stream = await result.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var block = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(block, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > maximumViewBytes) throw new InvalidDataException("Assistant state view is too large.");
            buffer.Write(block, 0, read);
        }
        return JsonSerializer.Deserialize<AssistantContextLocalView>(buffer.ToArray(), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("Assistant state view is empty.");
    }

    public async Task<HttpStatusCode> RequestAssistantContextAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, AssistantContextHttp.Prefix + "/request");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await ReadTokenAsync(cancellationToken).ConfigureAwait(false));
        using var result = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        // Do not retry an uncertain dispatch. Observe the independent view.
        return result.StatusCode;
    }

    public async Task<HttpStatusCode> RequestAutomaticAssistantContextAsync(Guid session, CancellationToken cancellationToken)
    {
        if(session==Guid.Empty)throw new ArgumentException("Expected local assistant session",nameof(session));
        using var request = new HttpRequestMessage(HttpMethod.Post, AssistantContextHttp.Prefix + "/request/automatic/" + session.ToString("D"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await ReadTokenAsync(cancellationToken).ConfigureAwait(false));
        using var result = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        // HTTP accepted is not a snapshot. The independent GET observes results.
        return result.StatusCode;
    }

    public Task<CloudReaderActivitySnapshot> GetCloudReaderActivityAsync(CancellationToken cancellationToken) =>
        SendAsync<CloudReaderActivitySnapshot>(HttpMethod.Get, CloudReadHttp.Prefix + "/activity", null, cancellationToken);

    public Task RequestCloudHistoryAsync(CloudReadHistoryRequest selection, CancellationToken cancellationToken) =>
        PostCloudAsync("/history", selection, cancellationToken);

    public Task MarkCloudReadAsync(CloudReadMarkRequest selection, CancellationToken cancellationToken) =>
        PostCloudAsync("/read", selection, cancellationToken);

    private async Task PostCloudAsync(string path, object selection, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, CloudReadHttp.Prefix + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await ReadTokenAsync(cancellationToken).ConfigureAwait(false));
        request.Content = JsonContent.Create(selection);
        using var result = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        result.EnsureSuccessStatusCode();
    }

    public Task<RelayStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        SendAsync<RelayStatus>(HttpMethod.Get, "/api/status", null, cancellationToken);

    public Task<MessagePage> GetMessagesAsync(long cursor, CancellationToken cancellationToken) =>
        SendAsync<MessagePage>(HttpMethod.Get, $"/api/messages?after={cursor}&limit=100", null, cancellationToken);

    public async Task<ThreadChangePage?> GetThreadChangesAsync(long cursor, CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync<ThreadChangePage>(HttpMethod.Get,
                $"/api/thread-changes?after={cursor}&limit=100", null, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // older relay; legacy history remains usable
        }
    }

    public Task<ChatMessage> SendMessageAsync(SendMessageRequest message, CancellationToken cancellationToken) =>
        message.AttachmentPreparation is { } prepared
            ? SendAsync<ChatMessage>(HttpMethod.Post,
                $"/api/attachments/preparation/{prepared.SessionId:D}/commit",
                new { message = message with { AttachmentPreparation = null }, attachmentIds = prepared.Files.Select(file => file.Id) },
                cancellationToken)
            : SendAsync<ChatMessage>(HttpMethod.Post, ConversationMessageRoutes.ForSend(message), message, cancellationToken);

    public Task<RelayStatus> RetryDeliveryAsync(CancellationToken cancellationToken) =>
        SendAsync<RelayStatus>(HttpMethod.Post, "/api/retry", null, cancellationToken);

    public Task<WorkPullStatus> DiscoverWorkAsync(CancellationToken cancellationToken) =>
        SendAsync<WorkPullStatus>(HttpMethod.Post, $"{CloudImportHttp.Prefix}/work-discovery", null, cancellationToken);

    public Task<CloudSource> RegisterDiscoveredWorkAsync(string operationId, string conversationId, CancellationToken cancellationToken) =>
        SendAsync<CloudSource>(HttpMethod.Post,
            $"{CloudImportHttp.Prefix}/work-discovery/{Uri.EscapeDataString(operationId)}/select/{Uri.EscapeDataString(conversationId)}", null, cancellationToken);

    public Task<WorkPullStatus> ListWorkAnswersAsync(string sourceId, CancellationToken cancellationToken) =>
        SendAsync<WorkPullStatus>(HttpMethod.Post,
            $"{CloudImportHttp.Prefix}/sources/{Uri.EscapeDataString(sourceId)}/work-answers", null, cancellationToken);

    public Task<WorkPullStatus> SelectWorkAnswerAsync(string operationId, string messageId, CancellationToken cancellationToken) =>
        SendAsync<WorkPullStatus>(HttpMethod.Post,
            $"{CloudImportHttp.Prefix}/work-answers/{Uri.EscapeDataString(operationId)}/select/{Uri.EscapeDataString(messageId)}", null, cancellationToken);

    public Task<WorkPullStatus> StartWorkRetrievalAsync(string sourceId, CancellationToken cancellationToken) =>
        SendAsync<WorkPullStatus>(HttpMethod.Post,
            $"{CloudImportHttp.Prefix}/sources/{Uri.EscapeDataString(sourceId)}/work-retrieval", null, cancellationToken);

    public Task<WorkPullStatus> ReadWorkRetrievalAsync(string operationId, CancellationToken cancellationToken) =>
        SendAsync<WorkPullStatus>(HttpMethod.Get,
            $"{CloudImportHttp.Prefix}/work-retrieval/{Uri.EscapeDataString(operationId)}", null, cancellationToken);

    public Task<CloudSource[]> GetCloudSourcesAsync(CancellationToken cancellationToken) =>
        SendAsync<CloudSource[]>(HttpMethod.Get, $"{CloudImportHttp.Prefix}/sources", null, cancellationToken);

    public Task<CloudSource> SaveCloudSourceAsync(SaveCloudSourceRequest source, CancellationToken cancellationToken) =>
        SendAsync<CloudSource>(HttpMethod.Post, $"{CloudImportHttp.Prefix}/sources", source, cancellationToken);

    public Task<CloudAnswerPage> ReadCloudAnswersAsync(string sourceId, long cursor, CancellationToken cancellationToken) =>
        SendAsync<CloudAnswerPage>(HttpMethod.Get,
            $"{CloudImportHttp.Prefix}/sources/{Uri.EscapeDataString(sourceId)}/answers?after={cursor}&limit=20", null, cancellationToken);

    internal const int MaxAttachmentFileBytes = 10 * 1024 * 1024;

    internal async Task<AttachmentDraftReceipt> PrepareAttachmentsAsync(IReadOnlyList<string> paths, CancellationToken token)
    {
        var session = await SendAsync<AttachmentPreparationReceipt>(HttpMethod.Post,
            "/api/attachments/preparation", null, token).ConfigureAwait(false);
        var files = new List<MessageAttachment>(paths.Count);
        long total = 0;
        foreach (string path in paths)
        {
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long size = source.Length;
            total += size;
            if (size > MaxAttachmentFileBytes || total > 20 * 1024 * 1024)
                throw new InvalidDataException("添付は1件10 MiB・合計20 MiBまでです。");
            string secret = await ReadTokenAsync(token).ConfigureAwait(false);
            var id = Guid.NewGuid();
            using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/attachments/preparation/{session.Id:D}/{id:D}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            request.Headers.Add("X-Attachment-Name", Uri.EscapeDataString(Path.GetFileName(path)));
            request.Content = new StreamContent(source);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentLength = size;
            using var response = await _httpClient.SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var file = await response.Content.ReadFromJsonAsync<MessageAttachment>(token).ConfigureAwait(false);
            if (file is null || file.Id != id || file.Length != size)
                throw new InvalidDataException("中継の添付受付結果が一致しません。");
            files.Add(file);
        }
        return new(session.Id, files.ToArray());
    }

    private async Task<string> ReadTokenAsync(CancellationToken token)
    {
        var value = (await File.ReadAllTextAsync(_tokenPath, token).ConfigureAwait(false)).Trim();
        if (value.Length == 0 || value.Any(char.IsControl))
            throw new InvalidDataException("中継の認証情報を読み取れません。起動スクリプトを再実行してください。");
        return value;
    }

    public async Task<byte[]> ReadAttachmentAsync(string messageId, MessageAttachment file, CancellationToken cancellationToken)
    {
        if (file.Length is < 0 or > MaxAttachmentFileBytes)
            throw new InvalidDataException("添付ファイルのサイズが無効です。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var token = (await File.ReadAllTextAsync(_tokenPath, ct).ConfigureAwait(false)).Trim();
        if (token.Length == 0 || token.Any(char.IsControl))
            throw new InvalidDataException("中継の認証情報を読み取れません。");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/messages/{Uri.EscapeDataString(messageId)}/attachments/{file.Id:D}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long announced && announced != file.Length)
            throw new InvalidDataException("添付ファイルのサイズが一致しません。");
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = new byte[file.Length];
        await source.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await source.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 ||
            !Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("添付ファイルの原本を確認できません。");
        return bytes;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? message,
        CancellationToken cancellationToken)
    {
        var token = (await File.ReadAllTextAsync(_tokenPath, cancellationToken).ConfigureAwait(false)).Trim();
        if (token.Length == 0 || token.Any(char.IsControl))
        {
            throw new InvalidDataException("中継の認証情報を読み取れません。起動スクリプトを再実行してください。");
        }

        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (message is not null)
        {
            request.Content = JsonContent.Create(message);
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var description = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    "中継の認証に失敗しました。起動スクリプトを再実行してください。",
                HttpStatusCode.NotFound when path == ConversationMessageRoutes.Threaded =>
                    "この中継はスレッド宛ての送信に対応していません。未分類には送信していません。",
                HttpStatusCode.BadRequest => "送信内容を受け付けられませんでした。",
                HttpStatusCode.RequestEntityTooLarge => "現在の中継の受信容量を超えています。",
                HttpStatusCode.Conflict => "保存済みの送信内容と一致しません。未確認のメッセージを確認してください。",
                _ => $"中継でエラーが発生しました（HTTP {(int)response.StatusCode}）。"
            };

            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
            {
                try
                {
                    var details = await response.Content.ReadFromJsonAsync<ApiError>(cancellationToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(details?.Error))
                    {
                        description += Environment.NewLine + details.Error;
                    }
                }
                catch (JsonException)
                {
                    // The HTTP status still gives an actionable error if the body is malformed.
                }
            }

            throw new HttpRequestException(description, null, response.StatusCode);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("中継から空の応答が返りました。");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("中継の応答形式を読み取れません。", error);
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
