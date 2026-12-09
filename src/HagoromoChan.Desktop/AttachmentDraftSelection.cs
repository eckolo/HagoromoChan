using System.IO;

namespace HagoromoChan.Desktop;

internal static class AttachmentDraftSelection
{
    internal static bool TryMerge(IReadOnlyList<string> existing, IReadOnlyList<string> added,
        int maxCount, out List<string> combined)
    {
        combined = new(existing);
        var paths = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        foreach (var path in added)
        {
            // Shell file-drop and the picker yield absolute paths. Do not dereference, upload or send here.
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !paths.Add(path))
                continue;
            if (combined.Count >= maxCount)
            {
                combined.Clear();
                return false;
            }
            combined.Add(path);
        }
        return true;
    }
}
