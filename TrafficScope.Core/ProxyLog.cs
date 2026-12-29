namespace TrafficScope.Core;

/// <summary>
/// A small log of proxy switching (proxy.log in the data folder), so a proxy left on can be explained afterwards.
/// It holds times, ports and results only: no addresses, bodies or passwords.
/// </summary>
public static class ProxyLog
{
    const long MaxBytes = 256 * 1024;
    static readonly object Gate = new();
    public static string FilePath => Path.Combine(FavoritesStore.DataDir, "proxy.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var file = FilePath;
                if (File.Exists(file) && new FileInfo(file).Length > MaxBytes)
                {
                    var keep = File.ReadAllLines(file);
                    File.WriteAllLines(file, keep.Skip(keep.Length / 2));   // drop the older half
                }
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
