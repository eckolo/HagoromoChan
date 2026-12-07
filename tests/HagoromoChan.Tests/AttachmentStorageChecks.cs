using HagoromoChan.Contracts;
using HagoromoChan.Relay;

internal static class AttachmentStorageChecks
{
    public static void PersistenceAndBinding()
    {
        string folder = Directory.CreateTempSubdirectory("hagoromo-attachments-").FullName;
        try
        {
            string db = Path.Combine(folder, "conversations.db");
            var id = Guid.NewGuid();
            var requestId = Guid.NewGuid().ToString("D");
            var request = new SendMessageRequest(requestId, "", null);
            byte[] fixture = [0, 255, 17, 2];
            using var source = new MemoryStream(fixture);
            var attachment = PreparedAttachment.Read(id, "拡張子なし", source, fixture.Length);
            fixture[1] = 0;
            using (var store = new ChatStore(db))
            {
                var issued = store.AddUserMessageWithAttachments(request, [attachment]);
                var retry = store.AddUserMessageWithAttachments(request, [attachment]);
                Check(issued.Id == requestId && issued.Sequence == retry.Sequence);
                Throws<ConflictException>(() => store.AddUserMessage(request));
                Throws<ConflictException>(() => store.AddUserMessageWithAttachments(
                    new SendMessageRequest(Guid.NewGuid().ToString("D"), "other", null), [attachment]));
                var plain = store.AddUserMessage(new SendMessageRequest(Guid.NewGuid().ToString("D"), "通常文", null));
                Throws<KeyNotFoundException>(() => store.OpenMessageAttachment(plain.Id, id));
                Check(store.ReadMessages(0, 10).Messages.Count == 2);
            }
            using (var store = new ChatStore(db))
            {
                var item = store.OpenMessageAttachment(requestId, id);
                using var stream = item.Original;
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                Check(item.Descriptor.Name == "拡張子なし" && bytes.ToArray().SequenceEqual(new byte[] { 0, 255, 17, 2 }));
                Check(Directory.GetFiles(db + ".attachments").Length == 1);
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    public static void InvalidSnapshotsAndRollback()
    {
        var id = Guid.NewGuid();
        using var source = new MemoryStream([12, 34]);
        Throws<ValidationException>(() => PreparedAttachment.Read(id, "../escape", source, 2));
        Throws<ValidationException>(() => PreparedAttachment.Read(id, "x", source, PreparedAttachment.MaximumBytes + 1));
        Throws<ValidationException>(() => PreparedAttachment.Read(id, "x", source, 1));
        source.Position = 0;
        Throws<ValidationException>(() => PreparedAttachment.Read(id, "x", source, 3));
        source.Position = 0;
        var attachment = PreparedAttachment.Read(id, "x", source, 2);
        string folder = Directory.CreateTempSubdirectory("hagoromo-attachments-").FullName;
        try
        {
            string db = Path.Combine(folder, "conversations.db");
            string originals = Directory.CreateDirectory(db + ".attachments").FullName;
            File.WriteAllBytes(Path.Combine(originals, id.ToString("D")), [55, 55]);
            using var store = new ChatStore(db);
            var requestId = Guid.NewGuid().ToString("D");
            var request = new SendMessageRequest(requestId, "rollback", null);
            Throws<ValidationException>(() => store.AddUserMessageWithAttachments(request, [attachment, attachment]));
            Throws<ConflictException>(() => store.AddUserMessageWithAttachments(request, [attachment]));
            Check(store.ReadMessages(0, 10).Messages.Count == 0);
            Throws<KeyNotFoundException>(() => store.OpenMessageAttachment(requestId, id));
            Check(store.GetStatus().QueuedCount == 0);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static void Check(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Attachment invariant did not hold.");
    }
}
