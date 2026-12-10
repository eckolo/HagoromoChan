using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

internal sealed partial class AttachmentPreparation
{
    private readonly Dictionary<Guid, IncomingSlot> incomingFiles = new();

    private sealed class IncomingSlot(string target, string name, string hash, int bytes, DateTimeOffset expires)
    {
        public string Target { get; } = target;
        public string Name { get; } = name;
        public string Hash { get; } = hash;
        public byte[] Buffer { get; } = new byte[bytes];
        public DateTimeOffset Expires { get; } = expires;
        public int Written { get; set; }
        public PreparedAttachment? Prepared { get; set; }
    }

    private void PruneIncoming(DateTimeOffset now)
    {
        foreach (var entry in incomingFiles.Where(pair => pair.Value.Expires <= now).ToArray())
            RemoveIncoming(entry.Key, entry.Value);
    }

    private void RemoveIncoming(Guid id, IncomingSlot slot)
    {
        reserved -= slot.Buffer.Length;
        incomingFiles.Remove(id);
    }

    internal (int NextOffset, bool Complete) StageIncomingPage(string target, Guid id, string name, int total,
        string sha256, int offset, byte[] page)
    {
        PreparedAttachment.ValidateInput(id, name, total);
        if (sha256.Length != 64 || sha256.Any(c => !Uri.IsHexDigit(c)) || offset < 0 ||
            offset > total || page.Length > total - offset || page.Length > ChatStore.AttachmentPageBytes ||
            (page.Length == 0 && total != 0))
            throw new ValidationException("添付の長さ・位置・ハッシュが無効です。");
        string hash = sha256.ToLowerInvariant();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Prune();
            if (!incomingFiles.TryGetValue(id, out var slot))
            {
                if (offset != 0)
                    throw new ValidationException("添付の先頭から再開してください。");
                var targetFiles = incomingFiles.Values.Where(item => item.Target == target).ToArray();
                if (incomingFiles.Count >= MaxSessions * MaxFiles || targetFiles.Length >= MaxFiles ||
                    targetFiles.Sum(item => (long)item.Buffer.Length) + total > MaxSessionBytes ||
                    reserved + total > MaxBytes)
                    throw new ValidationException("添付の件数または一時保持容量を超えました。");
                slot = new IncomingSlot(target, name, hash, total, clock.GetUtcNow() + Lifetime);
                incomingFiles.Add(id, slot);
                reserved += total;
            }

            if (slot.Target != target || slot.Hash != hash || slot.Name != name || slot.Buffer.Length != total)
                throw new ConflictException("同じ添付IDに異なる宛先または原本が指定されています。");
            if (offset < slot.Written)
            {
                if (page.Length > slot.Written - offset || !page.AsSpan().SequenceEqual(slot.Buffer.AsSpan(offset, page.Length)))
                    throw new ConflictException("既に受け取った添付断片と一致しません。");
                return (slot.Written, slot.Prepared is not null);
            }
            if (offset != slot.Written)
                throw new ValidationException("指定の位置から順に転送してください。");
            page.CopyTo(slot.Buffer.AsSpan(offset));
            slot.Written += page.Length;
            if (slot.Written == total)
            {
                slot.Prepared = PreparedAttachment.FromOwnedBytes(id, name, slot.Buffer);
                if (slot.Prepared.Descriptor.Sha256 != hash)
                {
                    RemoveIncoming(id, slot);
                    throw new ValidationException("添付のハッシュが一致しません。");
                }
            }
            return (slot.Written, slot.Prepared is not null);
        }
    }

    internal ChatMessage CommitIncoming(string target, Guid[] ids, Func<PreparedAttachment[], ChatMessage> save)
    {
        if (ids.Length is < 1 or > MaxFiles || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new ValidationException("添付IDの件数または内容が無効です。");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Prune();
            var files = new List<PreparedAttachment>(ids.Length);
            foreach (var id in ids)
            {
                if (!incomingFiles.TryGetValue(id, out var slot))
                    continue; // The durable store can still settle an identical retry.
                if (slot.Target != target || slot.Prepared is null)
                    throw new ValidationException("この発言に利用できる添付が用意されていません。", "attachment_not_prepared");
                files.Add(slot.Prepared);
            }
            var saved = save(files.ToArray());
            foreach (var id in ids)
                if (incomingFiles.TryGetValue(id, out var slot))
                    RemoveIncoming(id, slot);
            return saved;
        }
    }
}
