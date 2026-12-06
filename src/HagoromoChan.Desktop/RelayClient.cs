using System.IO;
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
        BaseAddress = SelectEndpoint(),
        Timeout = TimeSpan.FromSeconds(10)
    };

    private static Uri SelectEndpoint()
    {
        var endpoint = new UriBuilder("http://127.0.0.1:48732");
        endpoint.Port = RuntimeControl.ResolveRelayPort(endpoint.Port);
        return endpoint.Uri;
    }

    public RelayClient(string dataDirectory)
    {
        _tokenPath = Path.Combine(dataDirectory, "relay.token");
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
        SendAsync<ChatMessage>(HttpMethod.Post, ConversationMessageRoutes.ForSend(message), message, cancellationToken);

    public Task<RelayStatus> RetryDeliveryAsync(CancellationToken cancellationToken) =>
        SendAsync<RelayStatus>(HttpMethod.Post, "/api/retry", null, cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, SendMessageRequest? message,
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
