using System.Diagnostics;
using System.Text;

namespace Devlight;

internal static class RecoveryLog
{
    private const int MaxBytes = 64 * 1024;
    private static readonly object Sync = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Devlight", "recovery.log");

    internal static void Write(string message)
    {
        try
        {
            if (message.Length > 4096) message = message[..4096];
            string line = $"{DateTimeOffset.UtcNow:O} {message.Replace('\r', ' ').Replace('\n', ' ')}{Environment.NewLine}";
            lock (Sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var file = new FileInfo(LogPath);
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(line) > MaxBytes)
                    File.Move(LogPath, LogPath + ".1", overwrite: true);
                File.AppendAllText(LogPath, line);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Could not write Devlight recovery log: {exception.Message}");
        }
    }
}
