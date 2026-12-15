namespace ImageEdit;

internal static class Program
{
    /// <summary>Unexpected errors are written here so they can be diagnosed.</summary>
    public static readonly string ErrorLogPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImageEdit", "error.log");

    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportError(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) LogError(ex); };
        Application.Run(new MainForm());
    }

    private static void LogError(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath)!);
            File.AppendAllText(ErrorLogPath, $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{ex}\n\n");
        }
        catch { /* logging must never fail the app */ }
    }

    private static void ReportError(Exception ex)
    {
        LogError(ex);
        MessageBox.Show(
            $"Sorry, something went wrong:\n\n{ex.Message}\n\nYour pictures are still loaded, so you can carry on or save your work.\n\nDetails were saved to:\n{ErrorLogPath}",
            "ImageEdit", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
