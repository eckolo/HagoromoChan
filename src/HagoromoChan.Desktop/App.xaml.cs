using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class App : Application
{
    private FileStream? _instanceLock;
    private IDisposable? _stopRegistration;

    // Use one stable shell identity for the desktop UI across launches.
    private const string ShellApplicationId = "Eckolo.HagoromoChan.Desktop";

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--preview-motion", StringComparer.Ordinal))
        {
            base.OnStartup(e);
            if (!MotionPreviewSpec.TryParse(e.Args, out var spec) || spec is null)
            {
                Console.Error.WriteLine("[Desktop] Invalid motion preview arguments.");
                Shutdown(2);
                return;
            }
            try
            {
                var preview = new MotionPreviewWindow(spec);
                MainWindow = preview;
                preview.Show();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException)
            {
                Console.Error.WriteLine($"[Desktop] Preview failed: {error.Message}");
                Shutdown(1);
            }
            return;
        }

        var shellIdentityResult = SetCurrentProcessExplicitAppUserModelID(ShellApplicationId);
        if (shellIdentityResult < 0)
            Console.Error.WriteLine($"[Desktop] Could not set shell application identity: HRESULT=0x{shellIdentityResult:X8}");

        base.OnStartup(e);
        var requestedDiagnostic=e.Args.Contains(ReactionDiagnosticLaunch.Argument,StringComparer.Ordinal);
        var inheritedDiagnostic=ReactionDiagnosticLaunch.EnvironmentEnabled(Environment.GetEnvironmentVariable(ReactionDiagnosticLaunch.EnvironmentVariable));
        var installationRoot=Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) ?? AppContext.BaseDirectory;
        var revision=ReactionDiagnosticLaunch.ReadBuildRevision(installationRoot);
        Console.Error.WriteLine($"{DateTimeOffset.UtcNow:O} [ReactionDiagnostic] desktop-start pid={Environment.ProcessId} revision={revision} argument={requestedDiagnostic} environment={inheritedDiagnostic}");

        try
        {
            var configuredDirectory = Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR");
            var dataDirectory = string.IsNullOrWhiteSpace(configuredDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HagoromoChan")
                : Path.GetFullPath(configuredDirectory);

            Directory.CreateDirectory(dataDirectory);
            _instanceLock = new FileStream(Path.Combine(dataDirectory, "desktop.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var window = new MainWindow(dataDirectory,requestedDiagnostic);
            MainWindow = window;
            SessionEnding += (_, _) => window.NoteSessionEnding();
            _stopRegistration = RuntimeControl.WatchStop(() =>
                Dispatcher.BeginInvoke(new Action(window.RequestLocalExit)));
            window.Show();
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            MessageBox.Show("羽衣ちゃんはすでに起動しています。", "羽衣ちゃん",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show($"保存先を開けません。\n{error.Message}", "羽衣ちゃん",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _stopRegistration?.Dispose();
        _instanceLock?.Dispose();
        base.OnExit(e);
    }
}
