using System.Text.Json;

namespace ServidorClock.Core;

public sealed class VersionRecord
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTime TimeUtc { get; set; }
    public long Length { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class TrashRecord
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTime DeletedUtc { get; set; }
    public string DeletedBy { get; set; } = "";
    public string LastVersionId { get; set; } = "";
}

public enum AddStatus { Added, Unchanged, Unstable }

public sealed record AddOutcome(AddStatus Status, VersionRecord? Record);

public sealed record PurgeResult(int VersionsRemoved, int TrashRemoved);

internal sealed class StoreState
{
    public List<VersionRecord> Versions { get; set; } = new();
    public List<TrashRecord> Trash { get; set; } = new();
}

/// <summary>
/// Guarda as cópias dos arquivos (versões) e a lixeira. Tudo fica na pasta de dados internos, fora do
/// compartilhamento, então usuários comuns não alcançam. Cada cópia é gravada inteira antes de ser
/// registrada, e o registro é trocado de uma vez; uma queda deixa no máximo uma cópia "órfã", que a
/// limpeza remove sem perda.
/// </summary>
public sealed class VersionStore
{
    public const int RetentionDays = 30;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly StringComparison Cmp = StringComparison.OrdinalIgnoreCase;

    private readonly string _blobDir;
    private readonly string _stateFile;
    private readonly IClock _clock;
    private readonly IFileCopier _copier;
    private readonly object _lock = new();
    private StoreState _state = new();

    public VersionStore(string dataDir, IClock clock, IFileCopier? copier = null)
    {
        var root = System.IO.Path.Combine(dataDir, "versions");
        _blobDir = System.IO.Path.Combine(root, "blobs");
        _stateFile = System.IO.Path.Combine(root, "store.json");
        _clock = clock;
        _copier = copier ?? new AtomicFileCopier();
        Directory.CreateDirectory(_blobDir);
        if (File.Exists(_stateFile))
            _state = JsonSerializer.Deserialize<StoreState>(File.ReadAllText(_stateFile), Json) ?? new();
    }

    public AddOutcome AddVersion(string relativePath, string sourceFile)
    {
        var path = PathRules.Normalize(relativePath);
        var id = Guid.NewGuid().ToString("N");
        var blob = BlobPath(id);
        CopyResult? copy;
        try
        {
            copy = _copier.Copy(sourceFile, blob);
        }
        catch
        {
            DeleteQuietly(blob);
            throw;
        }
        if (copy == null)
        {
            DeleteQuietly(blob);
            return new AddOutcome(AddStatus.Unstable, null);
        }

        lock (_lock)
        {
            var latest = LatestLocked(path);
            if (latest != null && latest.Sha256 == copy.Sha256)
            {
                DeleteQuietly(blob);
                return new AddOutcome(AddStatus.Unchanged, latest);
            }
            var record = new VersionRecord
            {
                Id = id, Path = path, TimeUtc = _clock.UtcNow, Length = copy.Length, Sha256 = copy.Sha256,
            };
            _state.Versions.Add(record);
            try { Save(); }
            catch
            {
                _state.Versions.Remove(record);
                DeleteQuietly(blob);
                throw;
            }
            return new AddOutcome(AddStatus.Added, record);
        }
    }

    public VersionRecord? Latest(string relativePath)
    {
        lock (_lock) return LatestLocked(PathRules.Normalize(relativePath));
    }

    public IReadOnlyList<VersionRecord> VersionsOf(string relativePath)
    {
        var path = PathRules.Normalize(relativePath);
        lock (_lock)
            return _state.Versions.Where(v => v.Path.Equals(path, Cmp)).Reverse().ToList();
    }

    public VersionRecord? GetVersion(string id)
    {
        lock (_lock) return _state.Versions.FirstOrDefault(v => v.Id == id);
    }

    public IReadOnlyList<TrashRecord> ListTrash()
    {
        lock (_lock) return _state.Trash.OrderByDescending(t => t.DeletedUtc).ToList();
    }

    public TrashRecord? GetTrash(string id)
    {
        lock (_lock) return _state.Trash.FirstOrDefault(t => t.Id == id);
    }

    /// <summary>O arquivo foi apagado: a última cópia vira um item da lixeira. Devolve null se não havia cópia.</summary>
    public TrashRecord? MoveToTrash(string relativePath, string deletedBy)
    {
        var path = PathRules.Normalize(relativePath);
        lock (_lock)
        {
            var latest = LatestLocked(path);
            if (latest == null) return null;
            var record = new TrashRecord
            {
                Id = Guid.NewGuid().ToString("N"), Path = path, DeletedUtc = _clock.UtcNow,
                DeletedBy = deletedBy, LastVersionId = latest.Id,
            };
            _state.Trash.Add(record);
            Save();
            return record;
        }
    }

    /// <summary>Tira um item da lixeira (por exemplo, depois de restaurado). As versões continuam sujeitas ao prazo normal.</summary>
    public bool RemoveTrash(string trashId)
    {
        lock (_lock)
        {
            var t = _state.Trash.FirstOrDefault(x => x.Id == trashId);
            if (t == null) return false;
            _state.Trash.Remove(t);
            Save();
            return true;
        }
    }

    /// <summary>O arquivo foi renomeado ou movido: o histórico de versões acompanha o novo caminho.</summary>
    public void RenamePath(string oldPath, string newPath)
    {
        var from = PathRules.Normalize(oldPath);
        var to = PathRules.Normalize(newPath);
        lock (_lock)
        {
            foreach (var v in _state.Versions.Where(v => v.Path.Equals(from, Cmp))) v.Path = to;
            foreach (var t in _state.Trash.Where(t => t.Path.Equals(from, Cmp))) t.Path = to;
            Save();
        }
    }

    /// <summary>
    /// Restaura uma versão para o caminho dado. Nunca sobrescreve: se o nome já existe, a cópia
    /// restaurada ganha um nome novo. Confere a integridade (SHA-256) antes de entregar.
    /// Devolve o caminho final.
    /// </summary>
    public string RestoreTo(string versionId, string destinationFullPath)
    {
        VersionRecord version;
        lock (_lock)
            version = _state.Versions.FirstOrDefault(v => v.Id == versionId)
                      ?? throw new RuleException("Versão não encontrada.");
        var blob = BlobPath(version.Id);
        if (!File.Exists(blob))
            throw new RuleException("A cópia guardada não foi encontrada no disco.");

        var dir = System.IO.Path.GetDirectoryName(destinationFullPath)!;
        Directory.CreateDirectory(dir);
        var temp = System.IO.Path.Combine(dir, ".restoring-" + Guid.NewGuid().ToString("N"));
        try
        {
            var copy = _copier.Copy(blob, temp);
            if (copy == null || copy.Sha256 != version.Sha256 || copy.Length != version.Length)
                throw new RuleException("A cópia guardada está corrompida; a restauração foi cancelada.");

            for (int attempt = 0; attempt < 1000; attempt++)
            {
                var candidate = attempt == 0 ? destinationFullPath : AlternativeName(destinationFullPath, attempt);
                try
                {
                    File.Move(temp, candidate, overwrite: false);
                    return candidate;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    // já existe: tenta outro nome
                }
            }
            throw new RuleException("Não foi possível achar um nome livre para restaurar.");
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    /// <summary>Remove da lixeira e das versões o que passou do prazo. Mantém sempre a cópia mais recente de cada arquivo.</summary>
    public PurgeResult PurgeExpired()
    {
        var now = _clock.UtcNow;
        var limit = TimeSpan.FromDays(RetentionDays);
        lock (_lock)
        {
            int trashRemoved = 0;
            var versionsToRemove = new HashSet<string>();

            foreach (var t in _state.Trash.Where(t => t.DeletedUtc + limit <= now).ToList())
            {
                foreach (var v in _state.Versions.Where(v => v.Path.Equals(t.Path, Cmp) && v.TimeUtc <= t.DeletedUtc))
                    versionsToRemove.Add(v.Id);
                _state.Trash.Remove(t);
                trashRemoved++;
            }

            var protectedIds = new HashSet<string>(_state.Trash.Select(t => t.LastVersionId));
            foreach (var v in _state.Versions)
            {
                if (versionsToRemove.Contains(v.Id)) continue;
                bool isLatest = LatestLocked(v.Path)?.Id == v.Id;
                if (isLatest || protectedIds.Contains(v.Id)) continue;
                if (v.TimeUtc + limit <= now) versionsToRemove.Add(v.Id);
            }

            return CommitRemoval(versionsToRemove, trashRemoved);
        }
    }

    /// <summary>Esvazia a lixeira por inteiro (ação do administrador).</summary>
    public PurgeResult EmptyTrash()
    {
        lock (_lock)
        {
            var versionsToRemove = new HashSet<string>();
            foreach (var t in _state.Trash)
                foreach (var v in _state.Versions.Where(v => v.Path.Equals(t.Path, Cmp) && v.TimeUtc <= t.DeletedUtc))
                    versionsToRemove.Add(v.Id);
            int count = _state.Trash.Count;
            _state.Trash.Clear();
            return CommitRemoval(versionsToRemove, count);
        }
    }

    /// <summary>Elimina uma versão antes do prazo (ação do administrador). A cópia mais recente de um arquivo existente é protegida.</summary>
    public void PurgeVersion(string versionId)
    {
        lock (_lock)
        {
            var version = _state.Versions.FirstOrDefault(v => v.Id == versionId)
                          ?? throw new RuleException("Versão não encontrada.");
            bool latest = LatestLocked(version.Path)?.Id == version.Id;
            bool inTrash = _state.Trash.Any(t => t.LastVersionId == version.Id);
            if (latest && !inTrash)
                throw new RuleException("Esta é a cópia de segurança do arquivo atual e não pode ser eliminada.");
            var trashToRemove = _state.Trash.Where(t => t.LastVersionId == version.Id).ToList();
            foreach (var t in trashToRemove) _state.Trash.Remove(t);
            CommitRemoval(new HashSet<string> { version.Id }, trashToRemove.Count);
        }
    }

    /// <summary>Apaga cópias sem registro (sobras de uma queda). Não mexe em nada que esteja registrado.</summary>
    public int CleanOrphans()
    {
        lock (_lock)
        {
            var known = new HashSet<string>(_state.Versions.Select(v => v.Id));
            int removed = 0;
            foreach (var file in Directory.EnumerateFiles(_blobDir))
            {
                var name = System.IO.Path.GetFileName(file);
                if (!known.Contains(name))
                {
                    DeleteQuietly(file);
                    removed++;
                }
            }
            return removed;
        }
    }

    /// <summary>Confere se cada cópia registrada existe e tem o tamanho certo (e o SHA-256, se deep). Devolve os problemas.</summary>
    public IReadOnlyList<string> Verify(bool deep = false)
    {
        var problems = new List<string>();
        List<VersionRecord> versions;
        lock (_lock) versions = _state.Versions.ToList();
        foreach (var v in versions)
        {
            var blob = BlobPath(v.Id);
            if (!File.Exists(blob)) { problems.Add($"Cópia ausente: {v.Path} ({v.Id})"); continue; }
            if (new FileInfo(blob).Length != v.Length) { problems.Add($"Tamanho diferente: {v.Path} ({v.Id})"); continue; }
            if (deep && Atomic.Sha256File(blob) != v.Sha256) problems.Add($"Conteúdo alterado: {v.Path} ({v.Id})");
        }
        return problems;
    }

    public string BlobPath(string versionId) => System.IO.Path.Combine(_blobDir, versionId);

    // ---- internos ----

    private VersionRecord? LatestLocked(string normalizedPath) =>
        _state.Versions.LastOrDefault(v => v.Path.Equals(normalizedPath, Cmp));

    private PurgeResult CommitRemoval(HashSet<string> versionIds, int trashRemoved)
    {
        var removed = _state.Versions.Where(v => versionIds.Contains(v.Id)).ToList();
        _state.Versions.RemoveAll(v => versionIds.Contains(v.Id));
        Save(); // primeiro o registro; depois os arquivos (sobra de arquivo = órfão inofensivo)
        foreach (var v in removed) DeleteQuietly(BlobPath(v.Id));
        return new PurgeResult(removed.Count, trashRemoved);
    }

    private void Save() => Atomic.WriteAllText(_stateFile, JsonSerializer.Serialize(_state, Json));

    private static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }

    private static string AlternativeName(string fullPath, int attempt)
    {
        var dir = System.IO.Path.GetDirectoryName(fullPath)!;
        var name = System.IO.Path.GetFileNameWithoutExtension(fullPath);
        var ext = System.IO.Path.GetExtension(fullPath);
        var suffix = attempt == 1 ? " (restaurado)" : $" (restaurado {attempt})";
        return System.IO.Path.Combine(dir, name + suffix + ext);
    }
}
