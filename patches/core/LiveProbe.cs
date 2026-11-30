namespace TomorrowNeverDies;

// Diagnostics while someone plays: live.cfg next to the executable (key=value lines) is read again whenever it
// changes, so switches can be flipped at the exact spot a bug shows (no save states in this game).
// Only with TND_LIVE=1.
public static class LiveProbe
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("TND_LIVE") == "1";
    private static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "live.cfg");
    private static Dictionary<string, string> _values = new();
    private static long _nextCheck;
    private static DateTime _stamp;

    // bumped on every change of the file (log counters restart)
    public static int Version { get; private set; }

    public static bool Flag(string key)
    {
        if (!Enabled) return false;
        Poll();
        return _values.TryGetValue(key, out var v) && v == "1";
    }

    // the raw value, or null when live.cfg does not set the key (or the probe is off)
    public static string? Value(string key)
    {
        if (!Enabled) return null;
        Poll();
        return _values.TryGetValue(key, out var v) ? v : null;
    }

    public static int Int(string key)
    {
        if (!Enabled) return 0;
        Poll();
        return _values.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : 0;
    }

    private static void Poll()
    {
        var now = Environment.TickCount64;
        if (now < _nextCheck) return;
        _nextCheck = now + 250;
        try
        {
            if (!File.Exists(FilePath))
            {
                if (_values.Count > 0) { _values = new(); Version++; }
                return;
            }
            var stamp = File.GetLastWriteTimeUtc(FilePath);
            if (stamp == _stamp) return;
            _stamp = stamp;
            var values = new Dictionary<string, string>();
            foreach (var line in File.ReadAllLines(FilePath))
            {
                var eq = line.IndexOf('=');
                if (eq > 0) values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
            _values = values;
            Version++;
            Console.WriteLine($"[live] v{Version}: {string.Join(" ", values.Select(kv => $"{kv.Key}={kv.Value}"))}");
        }
        catch (IOException) { }
    }
}
