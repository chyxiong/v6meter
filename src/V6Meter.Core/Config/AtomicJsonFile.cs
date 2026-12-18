using System.Text.Json;

namespace V6Meter.Core.Config;

/// <summary>Do not expose a truncated file to the config watcher or to future launches.</summary>
internal static class AtomicJsonFile
{
    public static void Write<T>(string path, T value, bool overwrite)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, value, AppConfig.JsonOptions);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
