using System.IO.Pipes;
using System.Text.Json;
using HagoromoChan.Contracts;

internal static class RuntimeControlChecks
{
    public static void SnapshotIdentity()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new RuntimeSnapshot("one", "running", 1, 2, true, 3, false, "not-ready", null, now);
        var restored = JsonSerializer.Deserialize<RuntimeSnapshot>(JsonSerializer.Serialize(snapshot));
        True(restored == snapshot, "Runtime snapshot serialization round trip.");
        True(RuntimeControl.IsCurrentSnapshot(restored, "one", now), "Current snapshot accepted.");
        True(!RuntimeControl.IsCurrentSnapshot(restored, "two", now), "Different runtime session rejected.");
        True(!RuntimeControl.IsCurrentSnapshot(restored, "one", now.AddSeconds(12)), "Stale snapshot rejected.");
        True(!RuntimeControl.IsCurrentSnapshot(restored, "one", now.AddMinutes(-1)), "Future snapshot rejected.");
        True(!RuntimeControl.IsCurrentSnapshot(null, "one", now), "Missing snapshot not treated as ready.");

        var path = Path.Combine(Path.GetTempPath(), "HagoromoRuntimeTest");
        True(RuntimeControl.PipeName(path) == RuntimeControl.PipeName(path + Path.DirectorySeparatorChar),
            "Trailing path separator does not change the local control identity.");
        True(RuntimeControl.PipeName(path) != RuntimeControl.PipeName(path + "-other"),
            "Different data directories use separate control names.");
        if (OperatingSystem.IsWindows())
            True(RuntimeControl.PipeName(path) == RuntimeControl.PipeName(path.ToUpperInvariant()),
                "Windows case-insensitive path identity.");
    }

    public static void WindowsArgumentQuoting()
    {
        True(RuntimeControl.QuoteWindowsArgument("") == "\"\"", "Empty argument remains a distinct argument.");
        True(RuntimeControl.QuoteWindowsArgument(@"C:\開発 環境\app.exe") ==
            "\"C:\\開発 環境\\app.exe\"", "Space and Japanese path are preserved.");
        True(RuntimeControl.QuoteWindowsArgument(@"C:\folder\") ==
            "\"C:\\folder\\\\\"", "Trailing separator is doubled before the closing quote.");
        True(RuntimeControl.QuoteWindowsArgument("a\"b") == "\"a\\\"b\"", "Embedded quote escaped.");
    }

    public static void TunnelStdioCommandQuoting()
    {
        var plain = @"C:\Users\Example\AppData\Local\HagoromoChan\app\Relay\HagoromoChan.Relay.exe";
        True(RuntimeControl.BuildTunnelStdioCommand(plain) ==
            "\"C:\\\\Users\\\\Example\\\\AppData\\\\Local\\\\HagoromoChan\\\\app\\\\Relay\\\\HagoromoChan.Relay.exe\" --mcp-stdio",
            "Tunnel command preserves the Windows path separators.");
        foreach (var path in new[] { plain, @"D:\開発 環境\羽衣ちゃん\Relay.exe",
            @"\\server\share\app\Relay.exe", @"C:\user's folder\Relay.exe" })
        {
            var command = RuntimeControl.BuildTunnelStdioCommand(path);
            // Independent model of the quoted token in v0.0.21 parseCommandArgv:
            // backslash escapes the next character even inside double quotes.
            True(command[0] == '"', "Command starts with a quoted executable.");
            var decoded = new System.Text.StringBuilder();
            var index = 1;
            for (; index < command.Length; index++)
            {
                if (command[index] == '"') break;
                if (command[index] == '\\') index++;
                True(index < command.Length, "Escape is followed by a character.");
                decoded.Append(command[index]);
            }
            True(index < command.Length && command[index..] == "\" --mcp-stdio",
                "The executable is followed by the one fixed stdio argument.");
            True(decoded.ToString() == path, "The tunnel parser recovers the original executable.");
        }
    }

    public static void CommandProtocol() => RunCommandProtocol().GetAwaiter().GetResult();

    private static async Task RunCommandProtocol()
    {
        foreach (var (command, wireByte) in new (RuntimeCommand, byte)[] {
            (RuntimeCommand.Stop, 1), (RuntimeCommand.Restart, 2),
            (RuntimeCommand.RestartDesktop, 3), (RuntimeCommand.RestartTunnel, 4) })
        {
            using var onClient = new ScriptedConnection([1]);
            True(await RuntimeControl.ExchangeCommandAsync(onClient, command, default), "Accepted reply expected.");
            True(onClient.ToArray().SequenceEqual(new byte[] { wireByte }), "Command byte must remain stable.");
            RuntimeCommand? enqueued = null;
            var admission = new RuntimeCommandAdmission(value => { enqueued = value; return true; });
            await CheckReceive(onClient.ToArray(), admission, 1);
            True(enqueued == command, "The received command must reach the queue unmodified.");
        }

        var queueAccepts = false;
        var attempts = 0;
        var busy = new RuntimeCommandAdmission(_ => { attempts++; return queueAccepts; });
        await CheckReceive([], busy, 0);
        await CheckReceive([255], busy, 0);
        True(attempts == 0, "An empty or unknown request must not reach the queue.");
        await CheckReceive([2], busy, 0); // Queue refuses; the next request can still be offered.
        queueAccepts = true;
        await CheckReceive([2], busy, 1);
        await CheckReceive([3], busy, 0);
        True(attempts == 2, "No request reaches the queue while a command is in progress.");
        busy.Complete();
        await CheckReceive([3], busy, 1);
        True(attempts == 3, "Queue admission resumes after completion.");

        foreach (var response in new byte[][] { [], [0], [2] })
        {
            using var client = new ScriptedConnection(response);
            True(!await RuntimeControl.ExchangeCommandAsync(client, RuntimeCommand.Stop, default),
                "Missing, refused and malformed acknowledgements are not success.");
        }
    }

    private static async Task CheckReceive(byte[] request, RuntimeCommandAdmission admission, byte acknowledgement)
    {
        using var server = new ScriptedConnection(request);
        await RuntimeControl.ReceiveCommandAsync(server, admission, default);
        True(server.ToArray().SequenceEqual(new byte[] { acknowledgement }), "Expected one acknowledgement byte.");
    }

    private sealed class ScriptedConnection(byte[] input) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Test input is a single request or acknowledgement. Output stays in the base MemoryStream.
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(input.Length, buffer.Length);
            input.AsSpan(0, count).CopyTo(buffer.Span);
            input = input.AsSpan(count).ToArray();
            return ValueTask.FromResult(count);
        }
    }

    public static void WindowsPipeTransport()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows is required.");
        RunWindowsPipeTransport().GetAwaiter().GetResult();
    }

    private static async Task RunWindowsPipeTransport()
    {
        foreach (var accepted in new[] { true, false })
        {
            var pipeName = "HagoromoChan-test-" + Guid.NewGuid().ToString("N");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            async Task Serve()
            {
                await server.WaitForConnectionAsync(timeout.Token);
                var admission = new RuntimeCommandAdmission(command =>
                {
                    True(command == RuntimeCommand.Restart, "Expected control command over the real pipe.");
                    return accepted;
                });
                await RuntimeControl.ReceiveCommandAsync(server, admission, timeout.Token);
            }
            var serve = Serve();
            var client = RuntimeControl.SendAsync(pipeName, RuntimeCommand.Restart, timeout.Token);
            await Task.WhenAll(serve, client);
            True(await client == accepted, "The real pipe preserves acceptance and refusal.");
        }
    }

    private static void True(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
