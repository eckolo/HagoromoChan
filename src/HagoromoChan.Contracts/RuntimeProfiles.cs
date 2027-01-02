using System.Text.Json;
using System.Text.RegularExpressions;

namespace HagoromoChan.Contracts;

public sealed record RuntimeProfile(string Root, string? Name, string? BaseFile, string? ProfileFile, bool AttachmentsEnabled, bool CloudConversationsEnabled = true, bool AssistantContextEnabled = false, bool AssistantContextAutomaticEnabled = false)
{
    public static RuntimeProfile Resolve(string localRoot, string? profile, string? legacyRoot)
    {
        localRoot = Path.GetFullPath(localRoot);
        if (profile is not null && !Regex.IsMatch(profile, @"\A[a-z0-9][a-z0-9-]{0,39}\z",
                RegexOptions.CultureInvariant))
            throw new InvalidDataException("Invalid profile name. Use lowercase letters, digits or hyphens.");
        var dir = Path.Combine(localRoot, "settings");
        var defaults = Path.Combine(dir, "appsettings.json");
        var overlay = profile is null ? null : Path.Combine(dir, $"appsettings.{profile}.json");
        // An absent base file is normal for existing installations. A selected overlay is required.
        var hasBase = File.Exists(defaults);
        var baseSettings = hasBase ? Read(defaults) : default;
        var overrideSettings = overlay is not null ? Read(overlay) : default;
        var root = overrideSettings.DataDirectory ?? baseSettings.DataDirectory;
        var attachments = overrideSettings.AttachmentsEnabled ?? baseSettings.AttachmentsEnabled ?? false;
        var cloudConversations = overrideSettings.CloudConversationsEnabled ?? baseSettings.CloudConversationsEnabled ?? true;
        var assistantContext = overrideSettings.AssistantContextEnabled ?? baseSettings.AssistantContextEnabled ?? true; // verification branch only: explicit false still wins
        var assistantAutomatic = assistantContext && (overrideSettings.AssistantContextAutomaticEnabled ?? baseSettings.AssistantContextAutomaticEnabled ?? true); // verification branch only
        if (!hasBase && overlay is null && !string.IsNullOrWhiteSpace(legacyRoot))
            root = Path.GetFullPath(legacyRoot);
        if (root is not null && Path.IsPathRooted(root) && !Path.IsPathFullyQualified(root))
            throw new InvalidDataException("DataDirectory must be absolute or relative to the settings directory.");
        return new(Path.GetFullPath(root ?? localRoot, dir), profile, hasBase ? defaults : null, overlay, attachments, cloudConversations, assistantContext, assistantAutomatic);
    }

    private static (string? DataDirectory, bool? AttachmentsEnabled, bool? CloudConversationsEnabled, bool? AssistantContextEnabled, bool? AssistantContextAutomaticEnabled) Read(string path)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            string? root = null;
            bool? attachments = null;
            bool? cloudConversations = null;
            bool? assistantContext = null;
            bool? assistantAutomatic = null;
            foreach (var item in json.RootElement.EnumerateObject())
            {
                if (item.Name.Equals("DataDirectory", StringComparison.OrdinalIgnoreCase))
                {
                    if (root is not null || item.Value.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(item.Value.GetString()) ||
                        item.Value.GetString()!.Any(char.IsControl))
                        throw new JsonException();
                    root = item.Value.GetString();
                }
                else if (item.Name.Equals("AttachmentsEnabled", StringComparison.OrdinalIgnoreCase))
                {
                    if (attachments is not null || item.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new JsonException();
                    attachments = item.Value.GetBoolean();
                }
                else if (item.Name.Equals("CloudConversationsEnabled", StringComparison.OrdinalIgnoreCase))
                {
                    if (cloudConversations is not null || item.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new JsonException();
                    cloudConversations = item.Value.GetBoolean();
                }
                else if (item.Name.Equals("AssistantContextEnabled", StringComparison.OrdinalIgnoreCase))
                {
                    if (assistantContext is not null || item.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new JsonException();
                    assistantContext = item.Value.GetBoolean();
                }
                else if (item.Name.Equals("AssistantContextAutomaticEnabled", StringComparison.OrdinalIgnoreCase))
                {
                    if (assistantAutomatic is not null || item.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new JsonException();
                    assistantAutomatic = item.Value.GetBoolean();
                }
                // Newer versions may add settings. Unknown keys cannot affect an older runtime.
            }
            return (root, attachments, cloudConversations, assistantContext, assistantAutomatic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException($"Cannot read valid settings from {path}.", ex);
        }
    }
}
