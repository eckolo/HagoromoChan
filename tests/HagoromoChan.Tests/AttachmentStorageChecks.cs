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

    public static void ExpiryAndMemoryBudget()
    {
        var clock = new ManualTimeProvider();
        using var stage = new AttachmentPreparation(clock);
        Guid first = stage.Start().Id, second = stage.Start().Id, third = stage.Start().Id;
        byte[] sample = new byte[PreparedAttachment.MaximumBytes];
        StoredAttachment Add(Guid session, int bytes, Guid? id = null)
        {
            using var input = new MemoryStream(sample, 0, bytes);
            return stage.StageAsync(session, id ?? Guid.NewGuid(), "source", input,
                bytes, CancellationToken.None).GetAwaiter().GetResult();
        }

        var a = Add(first, sample.Length);
        Check(stage.Describe(first, Guid.Parse(a.Id)) == a);
        Throws<KeyNotFoundException>(() => stage.Describe(second, Guid.Parse(a.Id)));
        Throws<ConflictException>(() => Add(first, 0, Guid.Parse(a.Id)));
        Add(first, sample.Length);
        Throws<ValidationException>(() => Add(first, 1));
        Add(second, sample.Length);
        Add(second, sample.Length);
        Throws<ValidationException>(() => Add(third, 1));

        clock.Now += TimeSpan.FromMinutes(6);
        Throws<KeyNotFoundException>(() => stage.Describe(first, Guid.Parse(a.Id)));
        var fresh = stage.Start().Id;
        Add(fresh, sample.Length);
        using var shortSource = new MemoryStream([2, 3]);
        var retry = Guid.NewGuid();
        Throws<ValidationException>(() => stage.StageAsync(fresh, retry, "source", shortSource,
            3, CancellationToken.None).GetAwaiter().GetResult());
        Add(fresh, 2, retry);
    }

    public static void CommitAndNegotiateDelivery()
    {
        string folder = Directory.CreateTempSubdirectory("hagoromo-attachment-commit-").FullName;
        try
        {
            var clock = new ManualTimeProvider();
            using var stage = new AttachmentPreparation(clock);
            using var store = new ChatStore(Path.Combine(folder, "conversations.db"),
                bodyRetrievalEnabled: true, attachmentDeliveryEnabled: true);
            var subscribed = new Subscription("sub", "https://example.test/", "unused",
                DateTimeOffset.UtcNow.AddHours(1)) { BodyRetrievalProtocol = 1 };
            store.SaveSubscription(subscribed);
            var batch = stage.Start().Id;
            var fileId = Guid.NewGuid();
            using var data = new MemoryStream([12, 255, 0, 7]);
            var file = stage.StageAsync(batch, fileId, "raw", data, 4, CancellationToken.None)
                .GetAwaiter().GetResult();
            var request = new SendMessageRequest(Guid.NewGuid().ToString("D"), "", null);
            var submission = new PreparedMessageSubmission(request, [fileId]);

            Throws<ValidationException>(() => stage.Commit(batch, submission, store));
            Check(stage.Describe(batch, fileId) == file && store.ReadMessages().Messages.Count == 0);
            store.SaveSubscription(subscribed with { AttachmentReceiveProtocol = 1 });
            var first = stage.Commit(batch, submission, store);
            var event1 = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
            Check(event1.Message.Id == first.Id && event1.AttachmentIds.SequenceEqual([file.Id]));
            var json = System.Text.Encoding.UTF8.GetString(WebhookClient.CreateEventBody(event1));
            Check(json.Contains("\"attachment_ids\":[\"" + file.Id + "\"]", StringComparison.Ordinal));
            Check(!json.Contains("raw", StringComparison.Ordinal));
            Throws<KeyNotFoundException>(() => stage.Describe(batch, fileId));
            clock.Now += TimeSpan.FromMinutes(6);
            Check(stage.Commit(batch, submission, store).Sequence == first.Sequence);
            Throws<ConflictException>(() => stage.Commit(batch,
                submission with { Message = request with { Text = "changed" } }, store));

            store.SaveSubscription(subscribed);
            var plain = store.AddUserMessage(new SendMessageRequest(Guid.NewGuid().ToString("D"), "本文のみ", null));
            var event2 = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
            Check(event2.Message.Id == plain.Id && event2.AttachmentIds.Count == 0);
            var oldJson = System.Text.Encoding.UTF8.GetString(WebhookClient.CreateEventBody(event2));
            Check(!oldJson.Contains("attachment_", StringComparison.Ordinal));
            store.MarkDelivered(event2.EventId);
            Check(store.GetNextDelivery(DateTimeOffset.UtcNow) is null);
            store.SaveSubscription(subscribed with { AttachmentReceiveProtocol = 1 });
            Check(store.GetNextDelivery(DateTimeOffset.UtcNow)?.EventId == event1.EventId);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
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
