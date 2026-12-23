using System.Text;
using System.Text.RegularExpressions;

namespace TsubasaDesk.Core.Diagnostics;

/// <summary>
/// Small, thread-safe, persistent diagnostic log for connection troubleshooting.
/// Messages are deliberately plain text and never include node passwords.
/// </summary>
public sealed partial class AppLog
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly string _filePath;

    public event Action? Changed;

    public string FilePath => _filePath;
    public string DirectoryPath => Path.GetDirectoryName(_filePath)!;

    public AppLog(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "app.log");
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);
    public void Core(string message) => Write("CORE", message);

    private void Write(string level, string message)
    {
        var clean = Redact(message).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0) return;
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {clean}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                var info = new FileInfo(_filePath);
                if (info.Exists && info.Length + Encoding.UTF8.GetByteCount(line) > MaxBytes)
                {
                    var previous = _filePath + ".1";
                    File.Move(_filePath, previous, overwrite: true);
                }
                File.AppendAllText(_filePath, line, new UTF8Encoding(false));
            }
            catch
            {
                // Diagnostics must never interrupt or crash the connection workflow.
            }
        }
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>Returns the most recent lines without locking the writer out of the file.</summary>
    public string ReadTail(int maxLines = 1200)
    {
        if (maxLines <= 0) return "";
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_filePath)) return "";
                using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var lines = new Queue<string>(maxLines);
                while (reader.ReadLine() is { } line)
                {
                    if (lines.Count == maxLines) lines.Dequeue();
                    lines.Enqueue(line);
                }
                return string.Join(Environment.NewLine, lines);
            }
            catch
            {
                return "";
            }
        }
    }

    private static string Redact(string value)
    {
        var masked = SecretPattern().Replace(value, "$1=••••••");
        masked = QuotedSecretPattern().Replace(masked, "$1••••••$3");
        return LinkSecretPattern().Replace(masked, "$1••••••");
    }

    [GeneratedRegex(@"((?:password|passwd|token|authorization|secret|psk)\s*[=:]\s*)[^\s,;}\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();

    [GeneratedRegex(@"(""(?:password|passwd|token|authorization|secret|psk)""\s*:\s*"")([^""]*)("")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotedSecretPattern();

    [GeneratedRegex(@"(tsubasa://[^\s/]+)[^\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkSecretPattern();
}
