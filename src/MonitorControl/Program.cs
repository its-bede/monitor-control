namespace MonitorControl;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\MonitorControl.SingleInstance", out var isFirst);
        if (!isFirst) return; // already running

        Application.ThreadException += (_, e) => Log.Error("Unhandled UI exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);

        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.System);
        Log.Info("Starting Monitor Control");
        Application.Run(new TrayContext(showSettings: args.Contains("--settings", StringComparer.OrdinalIgnoreCase)));
        Log.Info("Exited");
    }
}
