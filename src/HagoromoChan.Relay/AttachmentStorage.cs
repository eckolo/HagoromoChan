using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using HagoromoChan.Contracts;
using Microsoft.Data.Sqlite;

[assembly: InternalsVisibleTo("HagoromoChan.Tests")]

namespace HagoromoChan.Relay;

internal sealed record StoredAttachment(string Id, string Name, int Length, string Sha256);

// A prepared attachment owns an immutable, bounded snapshot in memory.
internal sealed class PreparedAttachment
{
    internal const int MaximumBytes = 10 * 1024 * 1024;
    private readonly byte[] bytes;

    internal StoredAttachment Descriptor { get; }

    private PreparedAttachment(StoredAttachment descriptor, byte[] bytes)
    {
        Descriptor = descriptor;
        this.bytes = bytes;
    }

    internal static PreparedAttachment Read(Guid id, string displayName, Stream source, int length)
    {
        return ReadAsync(id, displayName, source, length, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal static async Task<PreparedAttachment> ReadAsync(Guid id, string displayName, Stream source,
        int length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ValidateInput(id, displayName, length);
        var buffer = new byte[length];
        try { await source.ReadExactlyAsync(buffer, cancellationToken); }
        catch (EndOfStreamException)
        {
            throw new ValidationException("添付ファイルのサイズが一致しません。");
        }
        if (await source.ReadAsync(new byte[1], cancellationToken) != 0)
            throw new ValidationException("添付ファイルのサイズが一致しません。");
        return FromOwnedBytes(id, displayName, buffer);
    }

    internal static void ValidateInput(Guid id, string displayName, int length)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(displayName) || displayName.Length > 255 ||
            displayName is "." or ".." || displayName.Any(c => char.IsControl(c) || c is '/' or '\\' or ':'))
            throw new ValidationException("添付のIDまたは表示名が無効です。");
        if (length is < 0 or > MaximumBytes)
            throw new ValidationException("添付ファイルの送信上限を超えています。");
    }

    internal static PreparedAttachment FromOwnedBytes(Guid id, string displayName, byte[] buffer)
    {
        ValidateInput(id, displayName, buffer.Length);
        return new(new StoredAttachment(id.ToString("D"), displayName, buffer.Length,
            Convert.ToHexStringLower(SHA256.HashData(buffer))), buffer);
    }

    internal void MakeDurable(string folder)
    {
        Directory.CreateDirectory(folder);
        string original = Path.Combine(folder, Descriptor.Id);
        if (File.Exists(original))
        {
            using var file = File.OpenRead(original);
            if (file.Length != Descriptor.Length ||
                !Convert.ToHexStringLower(SHA256.HashData(file)).Equals(Descriptor.Sha256, StringComparison.Ordinal))
                throw new ConflictException("同じ添付IDに異なる原本が保存されています。");
            return;
        }

        // Rename within the profile. A crash can leave an orphan but never exposes a
        // partial file through the message index; orphan recovery is a separate step.
        string pending = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(pending, original);
        }
        finally
        {
            if (File.Exists(pending))
                File.Delete(pending);
        }
    }
}

public sealed partial class ChatStore
{
    internal const int AttachmentProtocolVersion = 1;
    internal bool AttachmentDeliveryEnabled { get; }
    private readonly string? attachmentFolder;

    private bool CanDeliverAttachments(SavedSubscription? saved, DateTimeOffset now) =>
        AttachmentDeliveryEnabled && saved is { Active: true } && saved.Subscription.RefreshBefore > now &&
        saved.Subscription.AttachmentReceiveProtocol == AttachmentProtocolVersion;

    internal ChatMessage? ReplayAttachedUserMessage(SendMessageRequest request, Guid[] ids)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestId = ValidateRequestId(request.RequestId);
        var destination = NormalizeThreadDestination(request.Thread);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var message = FindMessage(requestId, tx);
            if (message is not null && (message.Role != "user" || message.Text != request.Text ||
                message.InReplyTo != request.InReplyTo || ReadThreadIntent(requestId, tx) != destination ||
                !ReadAttachmentList(requestId, tx).Select(file => file.Id).SequenceEqual(ids.Select(id => id.ToString("D")))))
                throw new ConflictException("同じ送信IDに異なる内容が指定されています。");
            tx.Commit();
            return message;
        }
    }

    internal ChatMessage AddUserMessageWithAttachments(SendMessageRequest request,
        IReadOnlyList<PreparedAttachment> attachments, bool requireAttachmentPeer = false)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        var batch = attachments.ToArray();
        if (batch.Length is < 1 or > 5 || batch.Any(item => item is null) ||
            batch.Sum(item => (long)item.Descriptor.Length) > 20L * 1024 * 1024 ||
            batch.Select(item => item.Descriptor.Id).Distinct(StringComparer.Ordinal).Count() != batch.Length)
            throw new ValidationException("添付ファイルの件数、合計サイズまたはIDが無効です。");
        if (attachmentFolder is null)
            throw new ValidationException("添付にはファイルを保存できるプロファイルが必要です。");
        // This save entry point is not exposed by HTTP, MCP or the desktop until
        // the caller can verify the target connection's file capability.
        return SaveUserMessage(request, batch, requireAttachmentPeer);
    }

    private StoredAttachment[] ReadAttachmentList(string messageId, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, display_name, byte_length, sha256
            FROM message_attachments WHERE message_id = $message ORDER BY position;
            """;
        command.Parameters.AddWithValue("$message", messageId);
        using var rows = command.ExecuteReader();
        var result = new List<StoredAttachment>();
        while (rows.Read())
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2), rows.GetString(3)));
        return result.ToArray();
    }

    private static bool AttachmentIdsMatch(IEnumerable<StoredAttachment> files, Guid[]? ids) =>
        files.Select(file => file.Id).SequenceEqual((ids ?? []).Select(id => id.ToString("D")));

    private bool IncomingAttachmentRetryMatches(string messageId, Guid[]? ids,
        PreparedAttachment[]? prepared, SqliteTransaction transaction)
    {
        var saved = ReadAttachmentList(messageId, transaction);
        return AttachmentIdsMatch(saved, ids) &&
            (prepared is null || prepared.All(file => saved.Contains(file.Descriptor)));
    }

    private void SaveIncomingAttachmentList(string messageId, Guid[]? ids,
        PreparedAttachment[]? attachments, SqliteTransaction transaction)
    {
        if (ids is not { Length: > 0 })
            return;
        if (!AttachmentDeliveryEnabled || attachments is null ||
            !AttachmentIdsMatch(attachments.Select(file => file.Descriptor), ids))
            throw new ValidationException("確定できる添付原本が準備されていません。", "attachment_not_prepared");
        SaveAttachmentList(messageId, attachments, transaction);
    }

    private void SaveAttachmentList(string messageId, PreparedAttachment[] attachments, SqliteTransaction transaction)
    {
        if (attachments.Length == 0)
            return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$message", messageId);
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var length = command.Parameters.Add("$length", SqliteType.Integer);
        var hash = command.Parameters.Add("$hash", SqliteType.Text);
        var position = command.Parameters.Add("$position", SqliteType.Integer);
        command.CommandText = """
            INSERT INTO message_attachments(id, message_id, position, display_name, byte_length, sha256)
            VALUES ($id, $message, $position, $name, $length, $hash)
            ON CONFLICT(id) DO NOTHING;
            """;
        for (int index = 0; index < attachments.Length; index++)
        {
            var item = attachments[index].Descriptor;
            id.Value = item.Id;
            name.Value = item.Name;
            length.Value = item.Length;
            hash.Value = item.Sha256;
            position.Value = index;
            if (command.ExecuteNonQuery() != 1)
                throw new ConflictException("指定された添付IDは既に別の発言に使われています。");
        }
        foreach (var attachment in attachments)
            attachment.MakeDurable(attachmentFolder!);
    }

    internal const int AttachmentPageBytes = 12 * 1024;

    internal (StoredAttachment Descriptor, byte[] Data, int? NextOffset) ReadAttachmentPage(
        string requestId, Guid attachmentId, int offset)
    {
        requestId = ValidateRequestId(requestId);
        lock (gate)
        {
            ThrowIfDisposed();
            var saved = ReadSavedSubscription();
            if (!CanDeliverAttachments(saved, DateTimeOffset.UtcNow))
                throw new ValidationException("添付を取得できる購読が有効ではありません。");
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT 1 FROM outbox WHERE request_id = $request AND subscription_id = $subscription;
                    """;
                command.Parameters.AddWithValue("$request", requestId);
                command.Parameters.AddWithValue("$subscription", saved!.Subscription.Id);
                if (command.ExecuteScalar() is null)
                    throw new KeyNotFoundException("この購読で利用できる発言ではありません。");
            }
            var (item, original) = OpenMessageAttachment(requestId, attachmentId);
            using (original)
            {
                if (offset < 0 || offset > item.Length || (offset == item.Length && item.Length != 0))
                    throw new ValidationException("添付の読み取り位置が無効です。");
                if (original.Length != item.Length)
                    throw new IOException("添付の保存内容が見つからないか、サイズが一致しません。");
                original.Position = offset;
                var data = new byte[Math.Min(AttachmentPageBytes, item.Length - offset)];
                original.ReadExactly(data);
                int end = offset + data.Length;
                return (item, data, end < item.Length ? end : null);
            }
        }
    }

    // Authorization of the requester belongs to the transport. Even an authorized
    // transport can only resolve an attachment by its owning message and its ID.
    internal (StoredAttachment Descriptor, Stream Original) OpenMessageAttachment(string messageId, Guid attachmentId)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var item = ReadAttachmentList(messageId, tx)
                .SingleOrDefault(x => x.Id == attachmentId.ToString("D"))
                ?? throw new KeyNotFoundException("発言に指定された添付がありません。");
            tx.Commit();
            return (item, File.OpenRead(Path.Combine(attachmentFolder!, item.Id)));
        }
    }
}
