using System.Text.Json;

namespace ServidorClock.Core;

/// <summary>
/// Descobre quem fez a ação sobre um arquivo. No protótipo não há como saber (o Windows entrega isso
/// pela auditoria de arquivos, que entra numa etapa posterior), então o padrão é "desconhecido".
/// </summary>
public interface IActorResolver
{
    string Resolve(string relativePath, HistoryAction action);
}

public sealed class UnknownActorResolver : IActorResolver
{
    public const string Unknown = "desconhecido";
    public string Resolve(string relativePath, HistoryAction action) => Unknown;
}

public sealed class LiveFile
{
    public long Length { get; set; }
    public long MtimeTicks { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed record SyncResult(int Created, int Modified, int Deleted, int Renamed, int Skipped, int Errors);

/// <summary>
/// Compara a pasta compartilhada com o que já foi visto e, a cada diferença, guarda uma cópia (versão),
/// manda para a lixeira o que sumiu e anota no histórico. É a base confiável: o vigia de arquivos do
/// Windows só avisa que vale rodar de novo, e se perder um aviso a varredura seguinte corrige.
/// Rodar duas vezes seguidas não duplica nada.
/// </summary>
public sealed class ShareSynchronizer
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _shareRoot;
    private readonly string _indexFile;
    private readonly VersionStore _versions;
    private readonly HistoryLog _history;
    private readonly IClock _clock;
    private readonly IActorResolver _resolver;
    private readonly object _lock = new();
    private readonly HashSet<string> _alerted = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, LiveFile> _index = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Um arquivo modificado há menos que isso é considerado "ainda sendo gravado" e fica para a próxima varredura.</summary>
    public TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(3);

    public ShareSynchronizer(string shareRoot, string dataDir, VersionStore versions, HistoryLog history,
        IClock clock, IActorResolver? resolver = null)
    {
        PathRules.EnsureSeparate(shareRoot, dataDir);
        _shareRoot = Path.GetFullPath(shareRoot);
        _indexFile = Path.Combine(dataDir, "index.json");
        _versions = versions;
        _history = history;
        _clock = clock;
        _resolver = resolver ?? new UnknownActorResolver();
        Directory.CreateDirectory(_shareRoot);
        if (File.Exists(_indexFile))
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, LiveFile>>(File.ReadAllText(_indexFile), Json);
            if (loaded != null) _index = new Dictionary<string, LiveFile>(loaded, StringComparer.OrdinalIgnoreCase);
        }
    }

    public string ShareRoot => _shareRoot;
    public int LiveCount { get { lock (_lock) return _index.Count; } }

    public static bool IsIgnored(string fileName) =>
        fileName.StartsWith("~$", StringComparison.Ordinal) ||
        fileName.StartsWith(".~lock", StringComparison.Ordinal) ||
        fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
        fileName.Contains(".tmp-", StringComparison.Ordinal) ||
        fileName.StartsWith(".restoring-", StringComparison.Ordinal) ||
        fileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    public SyncResult Reconcile()
    {
        lock (_lock)
        {
            int created = 0, modified = 0, deleted = 0, renamed = 0, skipped = 0, errors = 0;
            var now = _clock.UtcNow;

            // 1. O que existe agora na pasta
            var current = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var full in Directory.EnumerateFiles(_shareRoot, "*", options))
            {
                if (IsIgnored(Path.GetFileName(full))) continue;
                var rel = Path.GetRelativePath(_shareRoot, full).Replace('\\', '/');
                try { current[PathRules.Normalize(rel)] = new FileInfo(full); }
                catch (RuleException) { errors++; }
            }

            // 2. Novos e alterados
            var added = new List<string>();   // novos
            var changed = new List<string>(); // alterados
            foreach (var (rel, info) in current)
            {
                if (_index.TryGetValue(rel, out var known))
                {
                    if (known.Length == info.Length && known.MtimeTicks == info.LastWriteTimeUtc.Ticks) continue;
                    changed.Add(rel);
                }
                else added.Add(rel);
            }

            var gone = _index.Keys.Where(k => !current.ContainsKey(k)).ToList();

            // 3. Renomeações: arquivo que sumiu de um lugar e apareceu em outro com o mesmo conteúdo
            var renames = new List<(string From, string To, string Sha)>();
            if (gone.Count > 0 && added.Count > 0)
            {
                foreach (var rel in added.ToList())
                {
                    var info = current[rel];
                    if (IsUnsettled(info, now)) continue;
                    var candidates = gone.Where(g => _index[g].Length == info.Length).ToList();
                    if (candidates.Count == 0) continue;
                    string sha;
                    try { sha = Atomic.Sha256File(info.FullName); }
                    catch (IOException) { continue; }
                    var match = candidates.FirstOrDefault(g => _index[g].Sha256 == sha);
                    if (match == null) continue;
                    renames.Add((match, rel, sha));
                    gone.Remove(match);
                    added.Remove(rel);
                }
            }

            foreach (var (from, to, sha) in renames)
            {
                try
                {
                    _versions.RenamePath(from, to);
                    _index.Remove(from);
                    var info = current[to];
                    _index[to] = new LiveFile { Length = info.Length, MtimeTicks = info.LastWriteTimeUtc.Ticks, Sha256 = sha };
                    _history.Append(_resolver.Resolve(to, HistoryAction.Renamed), HistoryAction.Renamed, to, $"de {from}");
                    renamed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors++;
                    Alert(to, $"Falha ao registrar a renomeação: {ex.Message}");
                }
            }

            // 4. Novos e alterados: guarda cópia
            foreach (var rel in added.Concat(changed))
            {
                var info = current[rel];
                if (IsUnsettled(info, now)) { skipped++; continue; }
                bool isNew = !_index.ContainsKey(rel);
                try
                {
                    var outcome = _versions.AddVersion(rel, info.FullName);
                    if (outcome.Status == AddStatus.Unstable) { skipped++; continue; }

                    var record = outcome.Record!;
                    _index[rel] = new LiveFile { Length = record.Length, MtimeTicks = info.LastWriteTimeUtc.Ticks, Sha256 = record.Sha256 };
                    _alerted.RemoveWhere(a => a.StartsWith(rel + "|", StringComparison.OrdinalIgnoreCase));

                    if (outcome.Status == AddStatus.Added)
                    {
                        var action = isNew ? HistoryAction.Created : HistoryAction.Modified;
                        _history.Append(_resolver.Resolve(rel, action), action, rel, FormatSize(record.Length));
                        if (isNew) created++; else modified++;
                    }
                    else if (isNew && _versions.ListTrash().Any(t =>
                                 t.Path.Equals(rel, StringComparison.OrdinalIgnoreCase) && t.LastVersionId == record.Id))
                    {
                        // apagado antes e criado de novo com o mesmo conteúdo
                        _history.Append(_resolver.Resolve(rel, HistoryAction.Created), HistoryAction.Created, rel, FormatSize(record.Length));
                        created++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors++;
                    Alert(rel, $"Não foi possível guardar a cópia: {ex.Message}");
                }
            }

            // 5. Sumiram: vão para a lixeira
            foreach (var rel in gone)
            {
                try
                {
                    var actor = _resolver.Resolve(rel, HistoryAction.Deleted);
                    var trash = _versions.MoveToTrash(rel, actor);
                    if (trash == null)
                        Alert(rel, "O arquivo foi apagado, mas não havia cópia guardada para recuperar.");
                    _history.Append(actor, HistoryAction.Deleted, rel, trash == null ? "sem cópia" : "na lixeira");
                    _index.Remove(rel);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors++;
                    Alert(rel, $"Falha ao mover para a lixeira: {ex.Message}");
                }
            }

            SaveIndex();
            return new SyncResult(created, modified, deleted, renamed, skipped, errors);
        }
    }

    /// <summary>Avisa que um arquivo foi restaurado para dentro da pasta: guarda a cópia e atualiza o índice, sem registrar "criado".</summary>
    public void NoteRestored(string relativePath)
    {
        lock (_lock)
        {
            var rel = PathRules.Normalize(relativePath);
            var full = PathRules.Combine(_shareRoot, rel);
            var info = new FileInfo(full);
            var outcome = _versions.AddVersion(rel, full);
            if (outcome.Record == null) return;
            _index[rel] = new LiveFile
            {
                Length = outcome.Record.Length, MtimeTicks = info.LastWriteTimeUtc.Ticks, Sha256 = outcome.Record.Sha256,
            };
            SaveIndex();
        }
    }

    private bool IsUnsettled(FileInfo info, DateTime now)
    {
        var age = now - info.LastWriteTimeUtc;
        return age >= TimeSpan.Zero && age < Settle;
    }

    private void Alert(string path, string message)
    {
        // Só avisa na primeira vez para o mesmo problema, para não encher o histórico a cada varredura.
        if (!_alerted.Add(path + "|" + message)) return;
        try { _history.Append("sistema", HistoryAction.IntegrityAlert, path, message); }
        catch (IOException) { }
    }

    private void SaveIndex() => Atomic.WriteAllText(_indexFile, JsonSerializer.Serialize(_index, Json));

    private static string FormatSize(long bytes) =>
        bytes < 1024 ? $"{bytes} B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:F1} KB" : $"{bytes / 1024.0 / 1024.0:F1} MB";
}
