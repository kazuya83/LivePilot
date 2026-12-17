namespace LivePilot.Windows;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var single = new Mutex(true, "LivePilot.SingleInstance", out var first);
        if (!first) return;   // 二重に起動しない

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write($"unhandled: {e.Exception}");
        Application.Run(new TrayApp());
    }
}
