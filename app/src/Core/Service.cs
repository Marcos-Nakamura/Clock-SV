namespace ServidorClock.Core;

public sealed record LoginResult(bool Ok, string Message, string? UserName);

public sealed record StartupReport(int OrphansRemoved, IReadOnlyList<string> Problems);

public sealed record UserView(string Name, bool IsAdmin, bool Enabled, bool RemoteAccess,
    IReadOnlyDictionary<string, AccessLevel> Folders);

/// <summary>
/// Operações do sistema com as regras de quem pode o quê. Toda operação recebe o nome de quem está
/// pedindo e consulta o cadastro na hora: uma conta bloqueada perde o acesso imediatamente.
/// </summary>
public sealed class AdminService
{
    public const int MaxFailedLogins = 5;
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(15);

    // Hash fixo usado para gastar o mesmo tempo quando o usuário não existe (evita descobrir nomes pelo tempo de resposta).
    private static readonly string DummyHash = PasswordHasher.Hash("senha-que-nunca-sera-usada");

    private readonly UserRepository _users;
    private readonly HistoryLog _history;
    private readonly VersionStore _versions;
    private readonly ShareSynchronizer _sync;
    private readonly IClock _clock;
    private readonly object _loginLock = new();
    private readonly Dictionary<string, (int Fails, DateTime? LockedUntil)> _attempts = new(StringComparer.OrdinalIgnoreCase);

    public AdminService(UserRepository users, HistoryLog history, VersionStore versions, ShareSynchronizer sync, IClock clock)
    {
        _users = users;
        _history = history;
        _versions = versions;
        _sync = sync;
        _clock = clock;
    }

    // ---------- Entrada ----------

    public LoginResult Login(string name, string password, bool remote = false)
    {
        name = (name ?? "").Trim();
        var shown = name.Length > 64 ? name[..64] : name;
        lock (_loginLock)
        {
            var now = _clock.UtcNow;
            _attempts.TryGetValue(name, out var state);
            if (state.LockedUntil is { } until && until > now)
            {
                var minutes = (int)Math.Ceiling((until - now).TotalMinutes);
                _history.Append(shown, HistoryAction.LoginFailed, "", "conta bloqueada temporariamente");
                return new LoginResult(false, $"Conta bloqueada temporariamente. Tente novamente em {minutes} minuto(s).", null);
            }

            var user = _users.Find(name);
            bool passwordOk = PasswordHasher.Verify(password ?? "", user?.PasswordHash ?? DummyHash) && user != null;

            if (!passwordOk)
            {
                int fails = state.Fails + 1;
                if (fails >= MaxFailedLogins)
                {
                    _attempts[name] = (0, now + LockDuration);
                    _history.Append(shown, HistoryAction.LoginFailed, "", "senha incorreta");
                    _history.Append(shown, HistoryAction.LoginLocked, "", $"bloqueada por {LockDuration.TotalMinutes:0} minutos após {MaxFailedLogins} tentativas");
                    return new LoginResult(false, "Conta bloqueada temporariamente por excesso de tentativas.", null);
                }
                _attempts[name] = (fails, null);
                _history.Append(shown, HistoryAction.LoginFailed, "", "senha incorreta");
                return new LoginResult(false, "Usuário ou senha inválidos.", null);
            }

            _attempts.Remove(name);
            if (!user!.Enabled)
            {
                _history.Append(user.Name, HistoryAction.LoginFailed, "", "conta bloqueada pelo administrador");
                return new LoginResult(false, "Esta conta está bloqueada. Fale com o administrador.", null);
            }
            if (remote && !user.IsAdmin && !user.RemoteAccess)
            {
                _history.Append(user.Name, HistoryAction.LoginFailed, "", "sem permissão de acesso remoto");
                return new LoginResult(false, "Você não tem permissão para acessar de fora da empresa.", null);
            }
            _history.Append(user.Name, HistoryAction.LoginOk, "", remote ? "remoto" : "rede local");
            return new LoginResult(true, "Bem-vindo.", user.Name);
        }
    }

    /// <summary>Cria o primeiro administrador. Só funciona enquanto não existe nenhum usuário.</summary>
    public void CreateFirstAdmin(string name, string password)
    {
        if (_users.Count > 0) throw new ForbiddenException("O sistema já foi configurado.");
        _users.Add(name, password, isAdmin: true);
        _history.Append(name, HistoryAction.UserAdded, "", "primeiro administrador");
    }

    public bool NeedsSetup => _users.Count == 0;

    public bool IsAdmin(string name)
    {
        var user = _users.Find(name ?? "");
        return user is { IsAdmin: true, Enabled: true };
    }

    // ---------- Usuários (somente administrador) ----------

    public IReadOnlyList<UserView> ListUsers(string actor)
    {
        RequireAdmin(actor);
        return _users.List()
            .Select(u => new UserView(u.Name, u.IsAdmin, u.Enabled, u.RemoteAccess, u.Folders))
            .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void AddUser(string actor, string name, string password, bool isAdmin = false)
    {
        var admin = RequireAdmin(actor);
        _users.Add(name, password, isAdmin);
        _history.Append(admin.Name, HistoryAction.UserAdded, "", $"{name}{(isAdmin ? " (administrador)" : "")}");
    }

    public void RemoveUser(string actor, string name)
    {
        var admin = RequireAdmin(actor);
        if (admin.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            throw new RuleException("Você não pode remover a própria conta.");
        _users.Remove(name);
        _history.Append(admin.Name, HistoryAction.UserRemoved, "", name);
    }

    public void SetEnabled(string actor, string name, bool enabled)
    {
        var admin = RequireAdmin(actor);
        if (!enabled && admin.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            throw new RuleException("Você não pode bloquear a própria conta.");
        _users.SetEnabled(name, enabled);
        _history.Append(admin.Name, enabled ? HistoryAction.UserUnblocked : HistoryAction.UserBlocked, "", name);
    }

    public void SetPassword(string actor, string name, string password)
    {
        var admin = RequireAdmin(actor);
        _users.SetPassword(name, password);
        _history.Append(admin.Name, HistoryAction.PasswordChanged, "", name);
    }

    public void SetRemoteAccess(string actor, string name, bool allowed)
    {
        var admin = RequireAdmin(actor);
        _users.SetRemoteAccess(name, allowed);
        _history.Append(admin.Name, HistoryAction.RemoteAccessChanged, "", $"{name}: {(allowed ? "liberado" : "negado")}");
    }

    public void SetFolder(string actor, string name, string folder, AccessLevel level)
    {
        var admin = RequireAdmin(actor);
        _users.SetFolder(name, folder, level);
        var shown = PathRules.Normalize(folder);
        _history.Append(admin.Name, HistoryAction.PermissionChanged, shown, $"{name}: {LevelName(level)}");
    }

    // ---------- Acesso a pastas ----------

    public AccessLevel AccessTo(string userName, string relativePath)
    {
        var user = _users.Find(userName);
        return user == null ? AccessLevel.None : user.AccessTo(relativePath);
    }

    // ---------- Histórico ----------

    public IReadOnlyList<HistoryEntry> ListHistory(string actor, HistoryFilter? filter = null)
    {
        RequireAdmin(actor);
        return _history.Query(filter);
    }

    // ---------- Lixeira e versões ----------

    /// <summary>Administrador vê tudo; usuário comum vê só o que ele mesmo apagou.</summary>
    public IReadOnlyList<TrashRecord> ListTrash(string actor)
    {
        var user = RequireActive(actor);
        var all = _versions.ListTrash();
        if (user.IsAdmin) return all;
        return all.Where(t => t.DeletedBy.Equals(user.Name, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Restaura um item da lixeira para o lugar de origem. Devolve o caminho final (relativo).</summary>
    public string RestoreFromTrash(string actor, string trashId)
    {
        var user = RequireActive(actor);
        var trash = _versions.GetTrash(trashId) ?? throw new RuleException("Item da lixeira não encontrado.");
        if (!user.IsAdmin)
        {
            // Para quem não pode ver, o item "não existe" (não revela que é de outra pessoa).
            if (!trash.DeletedBy.Equals(user.Name, StringComparison.OrdinalIgnoreCase))
                throw new RuleException("Item da lixeira não encontrado.");
            if (user.AccessTo(trash.Path) < AccessLevel.Edit)
                throw new ForbiddenException("Você não tem permissão de edição nesta pasta.");
        }
        var finalRel = RestoreVersionInternal(trash.LastVersionId, trash.Path);
        _versions.RemoveTrash(trash.Id);
        _history.Append(user.Name, HistoryAction.Restored, finalRel, "da lixeira");
        return finalRel;
    }

    public IReadOnlyList<VersionRecord> ListVersions(string actor, string path)
    {
        RequireAdmin(actor);
        return _versions.VersionsOf(path);
    }

    /// <summary>Restaura uma versão específica (somente administrador).</summary>
    public string RestoreVersion(string actor, string versionId)
    {
        var admin = RequireAdmin(actor);
        var version = _versions.GetVersion(versionId) ?? throw new RuleException("Versão não encontrada.");
        var finalRel = RestoreVersionInternal(version.Id, version.Path);
        _history.Append(admin.Name, HistoryAction.Restored, finalRel, $"versão de {version.TimeUtc:yyyy-MM-dd HH:mm:ss} UTC");
        return finalRel;
    }

    public PurgeResult EmptyTrash(string actor)
    {
        var admin = RequireAdmin(actor);
        var result = _versions.EmptyTrash();
        _history.Append(admin.Name, HistoryAction.TrashEmptied, "", $"{result.TrashRemoved} item(ns), {result.VersionsRemoved} versão(ões)");
        return result;
    }

    public void PurgeVersion(string actor, string versionId)
    {
        var admin = RequireAdmin(actor);
        var version = _versions.GetVersion(versionId);
        _versions.PurgeVersion(versionId);
        _history.Append(admin.Name, HistoryAction.VersionPurged, version?.Path ?? "", versionId);
    }

    /// <summary>Limpeza automática do que passou de 30 dias. Rodada pelo próprio sistema.</summary>
    public PurgeResult RunMaintenance()
    {
        var result = _versions.PurgeExpired();
        if (result.TrashRemoved > 0 || result.VersionsRemoved > 0)
            _history.Append("sistema", HistoryAction.VersionPurged, "",
                $"prazo de {VersionStore.RetentionDays} dias: {result.TrashRemoved} item(ns), {result.VersionsRemoved} versão(ões)");
        return result;
    }

    /// <summary>
    /// Verificação feita sempre que o servidor liga: remove sobras de cópias interrompidas e confere
    /// se cada cópia registrada existe. Qualquer problema vai para o histórico como alerta.
    /// </summary>
    public StartupReport RunStartupChecks()
    {
        int orphans = _versions.CleanOrphans();
        var problems = _versions.Verify(deep: false);
        if (orphans > 0)
            _history.Append("sistema", HistoryAction.IntegrityAlert, "", $"{orphans} sobra(s) de cópia interrompida removida(s) na partida");
        foreach (var problem in problems.Take(50))
            _history.Append("sistema", HistoryAction.IntegrityAlert, "", problem);
        return new StartupReport(orphans, problems);
    }

    // ---------- Internos ----------

    private string RestoreVersionInternal(string versionId, string relativePath)
    {
        var destination = PathRules.Combine(_sync.ShareRoot, relativePath);
        var finalFull = _versions.RestoreTo(versionId, destination);
        var finalRel = Path.GetRelativePath(_sync.ShareRoot, finalFull).Replace('\\', '/');
        _sync.NoteRestored(finalRel);
        return finalRel;
    }

    private User RequireActive(string actor)
    {
        var user = _users.Find(actor ?? "");
        if (user == null || !user.Enabled)
            throw new ForbiddenException("Sessão inválida ou conta bloqueada.");
        return user;
    }

    private User RequireAdmin(string actor)
    {
        var user = RequireActive(actor);
        if (!user.IsAdmin) throw new ForbiddenException("Somente o administrador pode fazer isso.");
        return user;
    }

    private static string LevelName(AccessLevel level) => level switch
    {
        AccessLevel.Read => "somente leitura",
        AccessLevel.Edit => "leitura e edição",
        _ => "sem acesso",
    };
}
