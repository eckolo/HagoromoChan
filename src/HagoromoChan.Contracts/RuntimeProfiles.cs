using System.Text.Json;
using System.Text.RegularExpressions;

namespace HagoromoChan.Contracts;

public sealed record RuntimeProfile(string Root, string? Name, string? BaseFile, string? ProfileFile)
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
        var root = hasBase ? Read(defaults) : null;
        if (overlay is not null) root = Read(overlay) ?? root;
        if (!hasBase && overlay is null && !string.IsNullOrWhiteSpace(legacyRoot))
            root = Path.GetFullPath(legacyRoot);
        if (root is not null && Path.IsPathRooted(root) && !Path.IsPathFullyQualified(root))
            throw new InvalidDataException("DataDirectory must be absolute or relative to the settings directory.");
        return new(Path.GetFullPath(root ?? localRoot, dir), profile, hasBase ? defaults : null, overlay);
    }

    private static string? Read(string path)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            string? root = null;
            foreach (var item in json.RootElement.EnumerateObject())
            {
                if (!item.Name.Equals("DataDirectory", StringComparison.OrdinalIgnoreCase) ||
                    root is not null || item.Value.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(item.Value.GetString()) ||
                    item.Value.GetString()!.Any(char.IsControl))
                    throw new JsonException();
                root = item.Value.GetString();
            }
            return root;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException($"Cannot read valid settings from {path}.", ex);
        }
    }
}
