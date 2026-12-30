using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using HagoromoChan.Contracts;

namespace HagoromoChan.Launcher;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (!RuntimeLaunchArguments.TryParse(args,out var launch) || launch is null) return 2;
            var control = launch.Control is not null;
            var profile = launch.Profile;
            var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HagoromoChan");
            RuntimeProfile settings;
            try
            {
                settings = RuntimeProfile.Resolve(localRoot, profile, Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR"));
                var expected = Environment.GetEnvironmentVariable("HAGOROMO_EXPECTED_DATA_ROOT");
                if (!string.IsNullOrEmpty(expected) && !string.Equals(expected, settings.Root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("DataDirectory changed after selecting the installed app. Run the command again.");
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or NotSupportedException or IOException)
            {
                throw new StartupException(error is InvalidDataException ? error.Message : "DataDirectory is invalid.");
            }
            var root = settings.Root;
            if (control)
            {
                var command = args[0] switch
                {
                    "--stop" => RuntimeCommand.Stop,
                    "--restart" => RuntimeCommand.Restart,
                    "--restart-desktop" => RuntimeCommand.RestartDesktop,
                    _ => RuntimeCommand.RestartTunnel
                };
                return RuntimeControl.SendAsync(RuntimeControl.PipeName(root), command).GetAwaiter().GetResult() ? 0 : 2;
            }
            Directory.CreateDirectory(root);
            FileStream deploymentGuard;
            try
            {
                deploymentGuard = new FileStream(Path.Combine(root, "deployment.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
            {
                throw new StartupException("更新・配置中です。処理の完了後に起動してください。");
            }
            using var guard = deploymentGuard;
            FileStream instance;
            try
            {
                instance = new FileStream(Path.Combine(root, RuntimeControl.LockFile),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
            {
                // Already running. An ordinary second launch remains a
                // no-op. An explicit diagnostic launch cannot silently succeed.
                if (launch.ReactionDiagnostic)
                {
                    try { File.AppendAllText(Path.Combine(root,"logs","launcher.log"),
                        $"{DateTimeOffset.Now:O} Reaction diagnostic rejected: existing manager; requesterPid={Environment.ProcessId}{Environment.NewLine}"); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    return 2;
                }
                return 0;
            }

            using (instance)
            {
                // Lock order: deployment, then launcher. The updater holds the
                // deployment lock while requesting shutdown and switching app trees.
                guard.Dispose();
                using var supervisor = new Supervisor(settings, AppContext.BaseDirectory,launch.ReactionDiagnostic);
                supervisor.RunAsync().GetAwaiter().GetResult();
            }
            return 0;
        }
        catch (Exception error)
        {
            // Never include command lines, environment values or arbitrary transport responses.
            if (args.Length > 0 && args[0] is "--stop" or "--restart" or "--restart-desktop" or "--restart-tunnel") return 3;
            System.Windows.Forms.MessageBox.Show(
                "羽衣ちゃんを起動できません。起動・移行手順と logs/launcher.log を確認してください。\n"
                + (error is StartupException ? error.Message : error.GetType().Name),
                "羽衣ちゃん", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
            return 1;
        }
    }
}

internal sealed class StartupException(string message) : Exception(message);
