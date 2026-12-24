using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// Transport adapter boundary: only a reader with the correct authorized
// account scope may supply pages. The existing Dot subscription is not used
// to claim this authorization; no reader or credentials are installed here.
public interface ICloudConversationCatalogReader
{
    string Provider { get; }
    string AccountScope { get; }
    Task<CloudConversationCatalogPage> ReadPageAsync(string? cursor, CancellationToken cancellationToken);
}

public sealed class CloudConversationCatalogSync(ChatStore store)
{
    public async Task<CloudConversationCatalogReceipt> EnumerateAsync(
        ICloudConversationCatalogReader reader, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        // Validate the scope independently even for an empty enumeration.
        var provider = reader.Provider;
        var scope = reader.AccountScope;
        _ = store.ListCloudConversations(provider, scope);
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var observed = new HashSet<string>(StringComparer.Ordinal);
        int pages = 0, observations = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await reader.ReadPageAsync(cursor, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (page is null || page.Conversations is null || page.Conversations.Length > 100 ||
                page.NextCursor is { } next &&
                (next.Length is < 1 or > 8192 || !cursors.Add(next)))
                throw new ValidationException("Cloud catalog page or continuation cursor is invalid.");
            // Scope-check the entire page before accepting a single item.
            if (page.Conversations.Any(item => item?.Identity is not { } id ||
                id.Provider != provider || id.AccountScope != scope))
                throw new ValidationException("Cloud catalog page contains another account scope.");
            foreach (var item in page.Conversations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                store.UpsertCloudConversation(item);
                observed.Add(item.Identity.ConversationId);
                observations++;
            }
            pages++;
            // An empty or short page can still have a continuation.
            cursor = page.NextCursor;
            if (pages >= 10_000 && cursor is not null)
                throw new ValidationException("Cloud catalog enumeration exceeded its page budget.");
        }
        while (cursor is not null);
        return new(pages, observations, observed.Count, true);
    }
}
