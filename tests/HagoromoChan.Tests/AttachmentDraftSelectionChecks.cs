using HagoromoChan.Desktop;

internal static class AttachmentDraftSelectionChecks
{
    internal static void PickerAndDropShareSelection()
    {
        var paths = Enumerable.Range(0, 6).Select(n => Path.Combine(Path.GetTempPath(), $"fake-{n}.png")).ToArray();
        string[] existing = [paths[0], paths[1]];
        Check(AttachmentDraftSelection.TryMerge(existing, [paths[0].ToUpperInvariant(), paths[2], "relative.png", "", paths[2]], 5,
            out var combined) && combined.SequenceEqual(paths.Take(3)));
        Check(!AttachmentDraftSelection.TryMerge(existing, paths, 5, out _) && existing.SequenceEqual(paths.Take(2)));
        Check(AttachmentDraftSelection.TryMerge(existing, paths.Take(5).ToArray(), 5, out var full)
            && full.SequenceEqual(paths.Take(5)));
    }

    private static void Check(bool result)
    {
        if (!result) throw new InvalidOperationException("Attachment draft selection changed unexpectedly.");
    }
}
