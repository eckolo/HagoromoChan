using System.Globalization;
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
        var observed = new Dictionary<string, CloudConversationMetadata>(StringComparer.Ordinal);
        int pages = 0, observations = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await reader.ReadPageAsync(cursor, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (page is null || page.Conversations is null || page.Conversations.Length > 100 || page.RequiresFullRescan ||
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
                // Identity, scope, kind and conflicting source revisions remain
                // strict; optional display fields may be unresolved without
                // preventing the identity itself from appearing in the catalog.
                var saved = store.UpsertCloudConversation(NormalizeOptionalMetadata(item));
                observed[item.Identity.ConversationId] = saved.Metadata;
                observations++;
            }
            pages++;
            // An empty or short page can still have a continuation.
            cursor = page.NextCursor;
            if (pages >= 10_000 && cursor is not null)
                throw new ValidationException("Cloud catalog enumeration exceeded its page budget.");
        }
        while (cursor is not null);
        // Independent project evidence may have enriched a preceding page.
        var metadata = store.ListCloudConversations(provider, scope)
            .Where(thread => observed.ContainsKey(thread.Metadata.Identity.ConversationId))
            .Select(thread => thread.Metadata).ToArray();
        static bool ProjectResolved(CloudConversationMetadata item) =>
            item.ProjectKnown && (item.ProjectId is null || item.ProjectName is not null);
        return new(pages, observations, observed.Count, true,
            metadata.Count(item => item.Title is not null),
            metadata.Count(item => item.LatestMessageAt is not null),
            metadata.Count(ProjectResolved),
            metadata.Count(item => item.Title is not null && !item.TitleUnverified && item.LatestMessageAt is not null &&
                ProjectResolved(item)));
    }

    internal static CloudConversationMetadata NormalizeOptionalMetadata(CloudConversationMetadata item)
    {
        static string? KnownLabel(string? value) => !string.IsNullOrWhiteSpace(value) &&
            value.Length <= 4096 && !value.Any(char.IsControl) ? value : null;
        static bool ValidKey(string? value) => !string.IsNullOrWhiteSpace(value) &&
            value.Length <= 512 && value == value.Trim() && !value.Any(char.IsControl);
        var knownProject = item.ProjectKnown &&
            (item.ProjectId is null ? item.ProjectName is null : ValidKey(item.ProjectId));
        var projectName = knownProject && item.ProjectId is not null ? KnownLabel(item.ProjectName) : null;
        return item with
        {
            Title = KnownLabel(item.Title),
            TitleSourceUpdatedAt = KnownLabel(item.Title) is null ? null : item.TitleSourceUpdatedAt,
            TitleComparisonUpdatedAt = null, // local evidence only
            TitleVerifiedForListUpdatedAt = KnownLabel(item.Title) is null ? null : item.TitleVerifiedForListUpdatedAt,
            ProjectKnown = knownProject,
            ProjectId = knownProject ? item.ProjectId : null,
            ProjectName = projectName,
            ProjectNameUpdatedAt = projectName is null ? null : item.ProjectNameUpdatedAt,
            LatestExcerpt = item.LatestMessageAt.HasValue ? DisplayExcerpt(item.LatestExcerpt) : null
        };
    }

    // The catalog excerpt is a display hint, never the historical body.
    // Match the history's single-line preview without rejecting legal CR/LF
    // and without cutting a surrogate pair / combined grapheme in half.
    private static string? DisplayExcerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = text.Trim().Split(['\r', '\n', '\u2028', '\u2029'], 2)[0];
        line = new string(line.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (line.Length == 0) return null;
        var info = new StringInfo(line);
        var excerpt = info.LengthInTextElements > 64 ? info.SubstringByTextElements(0, 64) + "…" : line;
        // A pathological single text element must not overflow the storage
        // label limit. The source body is untouched and remains available.
        return excerpt.Length <= 4096 ? excerpt : null;
    }
}
