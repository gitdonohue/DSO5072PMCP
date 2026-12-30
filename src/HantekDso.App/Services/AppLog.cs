namespace HantekDso.App.Services;

/// <summary>Small append-only diagnostic log for startup and unhandled errors.</summary>
public static class AppLog
{
    private static readonly object Sync = new();

    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HantekDso50xx");

    public static string FilePath => Path.Combine(Directory, "app.log");

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                System.IO.Directory.CreateDirectory(Directory);
                File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
