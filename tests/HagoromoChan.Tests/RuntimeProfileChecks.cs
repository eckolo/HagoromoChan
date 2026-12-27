using HagoromoChan.Contracts;

internal static class RuntimeProfileChecks
{
    internal static void Resolve()
    {
        var root = Path.Combine(Path.GetTempPath(), "HagoromoChan profile tests " + Guid.NewGuid().ToString("N"));
        var dir = Directory.CreateDirectory(Path.Combine(root, "settings")).FullName;
        var baseFile = Path.Combine(dir, "appsettings.json");
        var profileFile = Path.Combine(dir, "appsettings.develop.json");
        var legacy = Path.Combine(root, "legacy");
        try
        {
            Check(RuntimeProfile.Resolve(root, null, null).Root == root, "default remains unchanged");
            Check(RuntimeProfile.Resolve(root, null, legacy).Root == legacy, "existing legacy startup");
            Reject(() => RuntimeProfile.Resolve(root, "develop", null), "missing overlay");
            Reject(() => RuntimeProfile.Resolve(root, "../develop", null), "profile path traversal");
            File.WriteAllText(baseFile, """{"DataDirectory":"../shared data"}""");
            File.WriteAllText(profileFile, "{}");
            var inherited = RuntimeProfile.Resolve(root, "develop", legacy);
            var shared = Path.Combine(root, "shared data");
            Check(inherited.Root == shared && inherited.Name == "develop" &&
                  inherited.BaseFile == baseFile && inherited.ProfileFile == profileFile,
                  "omitted DataDirectory inherits even in a named profile");
            Check(RuntimeProfile.Resolve(root, null, legacy).Root == shared, "JSON takes precedence over legacy variable");
            File.WriteAllText(profileFile, """{"DataDirectory":"../開発 用データ"}""");
            Check(RuntimeProfile.Resolve(root, "develop", legacy).Root == Path.Combine(root, "開発 用データ"),
                  "overlaid DataDirectory is relative to settings, not the working directory");
            Check(!Directory.Exists(shared), "resolving settings has no writes to the data directory");
            Check(!inherited.AttachmentsEnabled, "attachment transport is disabled by default");
            Check(inherited.CloudConversationsEnabled, "ordinary existing profiles enable cloud capability by default");
            File.WriteAllText(baseFile, """{"DataDirectory":"../shared data","AttachmentsEnabled":true}""");
            File.WriteAllText(profileFile, "{}");
            var enabled = RuntimeProfile.Resolve(root, "develop", legacy);
            Check(enabled.Root == shared && enabled.AttachmentsEnabled, "omitted attachment option inherits from base");
            File.WriteAllText(profileFile, """{"AttachmentsEnabled":false}""");
            var disabled = RuntimeProfile.Resolve(root, "develop", legacy);
            Check(disabled.Root == shared && !disabled.AttachmentsEnabled, "false overrides only the attachment option");
            File.WriteAllText(baseFile, """{"AttachmentsEnabled":true}""");
            Check(RuntimeProfile.Resolve(root, null, null) is { AttachmentsEnabled: true } common &&
                  common.Root == root, "attachments-only settings keep the normal data directory");
            File.WriteAllText(profileFile, """{"AttachmentsEnabled":"true"}""");
            Reject(() => RuntimeProfile.Resolve(root, "develop", null), "attachment option requires a JSON boolean");
            File.WriteAllText(profileFile, """{"AttachmentsEnabled":false,"attachmentsenabled":true}""");
            Reject(() => RuntimeProfile.Resolve(root, "develop", null), "duplicate attachment option");
            File.WriteAllText(profileFile, """{"DataDirectory":null}""");
            Reject(() => RuntimeProfile.Resolve(root, "develop", null), "invalid value");
            File.WriteAllText(baseFile, """{"DataDirectory":"../shared data","AttachmentsEnabled":true,"FutureBase":{"mode":2}}""");
            File.WriteAllText(profileFile, """{"FutureOverlay":[true,null],"AnotherFuture":7}""");
            var future = RuntimeProfile.Resolve(root, "develop", null);
            Check(future.Root == shared && future.AttachmentsEnabled, "unknown options do not block known settings or inheritance");
            Check(future.CloudConversationsEnabled, "cloud conversation capability is enabled by default");
            File.WriteAllText(baseFile, """{"AttachmentsEnabled":true,"CloudConversationsEnabled":true}""");
            File.WriteAllText(profileFile, "{}");
            Check(RuntimeProfile.Resolve(root, "develop", null).CloudConversationsEnabled == true,
                "cloud option is inherited with the regular configuration");
            File.WriteAllText(profileFile, """{"CloudConversationsEnabled":false}""");
            Check(RuntimeProfile.Resolve(root, "develop", null) is { CloudConversationsEnabled: false, AttachmentsEnabled: true },
                "cloud option can be overridden without changing attachment or data settings");
            File.WriteAllText(profileFile, """{"CloudConversationsEnabled":"true"}""");
            Reject(() => RuntimeProfile.Resolve(root, "develop", null), "cloud option requires a JSON boolean");
            File.WriteAllText(profileFile, """{"CloudConversationsEnabled":false,"cloudconversationsenabled":true}""");
            Reject(() => RuntimeProfile.Resolve(root, "develop", null), "duplicate cloud option");
            File.WriteAllText(profileFile, """{"FutureOverlay":true,"AttachmentsEnabled":123}""");
            Reject(() => RuntimeProfile.Resolve(root, "develop", null), "an unknown key must not mask an invalid known value");
            File.WriteAllText(profileFile, """{"FutureOverlay":""");
            Reject(() => RuntimeProfile.Resolve(root, "develop", null), "syntactically invalid JSON is still rejected");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Check(bool result, string description)
    {
        if (!result) throw new InvalidOperationException(description);
    }

    private static void Reject(Action action, string description)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException(description);
    }
}
