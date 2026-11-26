using static TauruSwapper.Native;

namespace TauruSwapper;

internal static class Program
{
    private static TrayApp? _app;

    [STAThread]
    private static void Main()
    {
        // dotnet.exe is a console program, so starting it from a shortcut opens a
        // console window. If that window belongs only to us, close it.
        var processes = new uint[4];
        if (GetConsoleProcessList(processes, (uint)processes.Length) == 1)
        {
            FreeConsole();
        }

        using var mutex = new Mutex(true, @"Local\TauruSwapper.PerMonitorDesktops", out bool firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("TauruSwapper is already running (look for the green number in the system tray).", "TauruSwapper",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        // whatever happens, don't leave windows hidden
        Application.ThreadException += (_, e) =>
        {
            _app?.EmergencyRestore();
            MessageBox.Show("TauruSwapper hit an error and has restored all windows.\n\n" + e.Exception, "TauruSwapper",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            _app?.Shutdown();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => _app?.EmergencyRestore();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _app?.EmergencyRestore();

        _app = new TrayApp();
        Application.Run(_app);
    }
}
