namespace TauruSwapper;

/// <summary>Small diagnostic log (tauruswapper.log next to TauruSwapper.dll). Only notable events are written.</summary>
internal static class Log
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Sync = new();
    private static string? _path;
    private static int _writes;

    public static bool Enabled { get; set; } = true;

    public static void Init(string path)
    {
        _path = path;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxBytes)
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    public static void Write(string message)
    {
        if (!Enabled || _path == null)
        {
            return;
        }
        lock (Sync)
        {
            try
            {
                // keep it small while running too: start afresh once it gets big
                if (++_writes % 100 == 0 && new FileInfo(_path).Length > MaxBytes)
                {
                    File.Delete(_path);
                }
                File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
