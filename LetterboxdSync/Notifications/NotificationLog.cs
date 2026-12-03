using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LetterboxdSync;

/// <summary>
/// When each rate-limited notification was last sent, so a condition that lasts for days does not
/// notify on every run. A small JSON dictionary beside the plugin configuration (key, time sent).
/// A Serializd account's key holds a hash of its email, never the address. Checking and claiming
/// a key is one step under a lock, because real-time playback and a scheduled run can reach the
/// same account at the same moment. A file that cannot be read counts as empty: the worst a lost
/// record does is one extra notification.
/// </summary>
internal static class NotificationLog
{
    private const string FileName = "jellyscribe-notification-log.json";

    /// <summary>Entries older than this are dropped whenever the file is written.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    private static readonly object _lock = new();
    private const string FloorPrefix = "floor|";
    private static readonly HashSet<string> _inProgress = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _clearedInFlight = new(StringComparer.Ordinal);
    private static Dictionary<string, DateTime>? _sent;
    private static string? _loadedFrom;

    /// <summary>Test seam for the clock.</summary>
    internal static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Test-only hook for the file location. Production never assigns it.</summary>
    internal static string? DataPathOverride { get; set; }

    /// <summary>Test hook: forget what is in memory so the next call reads the file again.</summary>
    internal static void ResetForTesting()
    {
        lock (_lock)
        {
            _sent = null;
            _loadedFrom = null;
            _inProgress.Clear();
            _clearedInFlight.Clear();
        }
    }

    private static string? DataPath
    {
        get
        {
            if (!string.IsNullOrEmpty(DataPathOverride))
                return DataPathOverride;
            var configFile = Plugin.Instance?.ConfigurationFilePath;
            var dir = string.IsNullOrEmpty(configFile) ? null : Path.GetDirectoryName(configFile);
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, FileName);
        }
    }

    /// <summary>The key for "Serializd refused this account's login". The same hashing as <see cref="LogRedaction.AccountTag"/>, in full.</summary>
    public static string SerializdRejectedKey(string? email)
        => "serializd-rejected|" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes((email ?? string.Empty).Trim().ToLowerInvariant())));

    /// <summary>
    /// Claims <paramref name="key"/> for one send. False when one was sent inside
    /// <paramref name="window"/> or another send for the key is under way. <see cref="Clear"/>
    /// lifts the window but not <paramref name="floor"/>: no key is ever sent more often than
    /// that. A caller that gets true must report back with <see cref="Sent"/> or <see cref="Failed"/>.
    /// </summary>
    public static bool TryBegin(string key, TimeSpan window, TimeSpan floor = default)
    {
        lock (_lock)
        {
            if (_inProgress.Contains(key))
                return false;
            var sent = Load();
            var now = UtcNow();
            if (sent.TryGetValue(key, out var last) && now - last < window)
                return false;
            if (floor > TimeSpan.Zero && sent.TryGetValue(FloorPrefix + key, out var lastEver) && now - lastEver < floor)
                return false;
            _inProgress.Add(key);
            return true;
        }
    }

    /// <summary>The send went out: start the key's window now.</summary>
    public static void Sent(string key)
    {
        lock (_lock)
        {
            _inProgress.Remove(key);
            var sent = Load();
            var now = UtcNow();
            sent[FloorPrefix + key] = now;
            // Cleared while this send was under way: the window stays lifted.
            if (!_clearedInFlight.Remove(key))
                sent[key] = now;
            Save();
        }
    }

    /// <summary>The send failed: record nothing, so the next attempt is allowed.</summary>
    public static void Failed(string key)
    {
        lock (_lock)
        {
            _inProgress.Remove(key);
            _clearedInFlight.Remove(key);
        }
    }

    /// <summary>
    /// Lifts the window for a key, for example when the account's password is changed. A send
    /// under way at that moment does not start a new window when it lands.
    /// </summary>
    public static void Clear(string key)
    {
        lock (_lock)
        {
            if (_inProgress.Contains(key))
                _clearedInFlight.Add(key);
            if (Load().Remove(key))
                Save();
        }
    }

    private static Dictionary<string, DateTime> Load()
    {
        var path = DataPath;
        if (_sent != null && string.Equals(_loadedFrom, path, StringComparison.Ordinal))
            return _sent;

        _sent = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        _loadedFrom = path;
        try
        {
            if (path != null && File.Exists(path))
                _sent = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(path))
                        ?? _sent;
        }
        catch (Exception)
        {
            _sent = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        }
        return _sent;
    }

    private static void Save()
    {
        var path = _loadedFrom;
        if (_sent == null || path == null)
            return;
        try
        {
            var cutoff = UtcNow() - KeepFor;
            foreach (var old in _sent.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                _sent.Remove(old);

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_sent));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception)
        {
            // The in-memory record still limits repeats until the server restarts.
        }
    }
}
