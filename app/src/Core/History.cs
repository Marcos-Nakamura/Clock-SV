using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServidorClock.Core;

public enum HistoryAction
{
    Created, Modified, Renamed, Deleted, Restored,
    UserAdded, UserRemoved, UserBlocked, UserUnblocked, PermissionChanged, RemoteAccessChanged, PasswordChanged,
    LoginOk, LoginFailed, LoginLocked,
    TrashEmptied, VersionPurged, IntegrityAlert,
}

public sealed record HistoryEntry(long Id, DateTime TimeUtc, string User, HistoryAction Action, string Path, string Details);

public sealed class HistoryFilter
{
    public string? User { get; set; }
    public HistoryAction? Action { get; set; }
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string? PathContains { get; set; }
    public int Limit { get; set; } = 500;
}

/// <summary>
/// Histórico de ações: um arquivo de linhas JSON, só com acréscimos. Se uma queda cortar a última
/// linha no meio, a leitura ignora essa linha e todo o resto continua válido.
/// </summary>
public sealed class HistoryLog
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _file;
    private readonly IClock _clock;
    private readonly object _lock = new();
    private long _lastId;

    public HistoryLog(string file, IClock clock)
    {
        _file = file;
        _clock = clock;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        foreach (var e in ReadAll()) _lastId = Math.Max(_lastId, e.Id);
    }

    public HistoryEntry Append(string user, HistoryAction action, string path = "", string details = "")
    {
        lock (_lock)
        {
            var entry = new HistoryEntry(++_lastId, _clock.UtcNow, user, action, path, details);
            var line = JsonSerializer.Serialize(entry, Json);
            // Se a última linha ficou cortada por uma queda, começa uma linha nova antes de gravar.
            bool needsNewline = false;
            if (File.Exists(_file))
            {
                using var check = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (check.Length > 0)
                {
                    check.Seek(-1, SeekOrigin.End);
                    needsNewline = check.ReadByte() != '\n';
                }
            }
            using var fs = new FileStream(_file, FileMode.Append, FileAccess.Write, FileShare.Read);
            var bytes = new System.Text.UTF8Encoding(false).GetBytes((needsNewline ? "\n" : "") + line + "\n");
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);
            return entry;
        }
    }

    public IReadOnlyList<HistoryEntry> Query(HistoryFilter? filter = null)
    {
        filter ??= new HistoryFilter();
        IEnumerable<HistoryEntry> items = ReadAll();
        if (!string.IsNullOrWhiteSpace(filter.User))
            items = items.Where(e => e.User.Equals(filter.User, StringComparison.OrdinalIgnoreCase));
        if (filter.Action != null) items = items.Where(e => e.Action == filter.Action);
        if (filter.FromUtc != null) items = items.Where(e => e.TimeUtc >= filter.FromUtc);
        if (filter.ToUtc != null) items = items.Where(e => e.TimeUtc <= filter.ToUtc);
        if (!string.IsNullOrWhiteSpace(filter.PathContains))
            items = items.Where(e => e.Path.Contains(filter.PathContains, StringComparison.OrdinalIgnoreCase));
        return items.OrderByDescending(e => e.Id).Take(Math.Max(1, filter.Limit)).ToList();
    }

    private List<HistoryEntry> ReadAll()
    {
        var result = new List<HistoryEntry>();
        if (!File.Exists(_file)) return result;
        lock (_lock)
        {
            using var fs = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<HistoryEntry>(line, Json);
                    if (entry != null) result.Add(entry);
                }
                catch (JsonException) { /* linha cortada por uma queda: ignora */ }
            }
        }
        return result;
    }
}
