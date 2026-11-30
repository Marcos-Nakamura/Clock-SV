using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServidorClock.Core;

public static class PasswordHasher
{
    private const int Iterations = 210_000; // recomendação atual para PBKDF2-SHA256
    private const int SaltSize = 16;
    private const int KeySize = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public static bool Verify(string password, string stored)
    {
        try
        {
            var parts = stored.Split('$');
            if (parts.Length != 4 || parts[0] != "pbkdf2-sha256") return false;
            var iterations = int.Parse(parts[1]);
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
        catch (OverflowException) { return false; }
    }
}

public static class PasswordPolicy
{
    public const int MinLength = 10;

    /// <summary>Devolve a mensagem de erro, ou null se a senha é aceitável.</summary>
    public static string? Check(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength)
            return $"A senha precisa ter pelo menos {MinLength} caracteres.";
        return null;
    }
}

public enum AccessLevel
{
    None = 0,
    Read = 1,
    Edit = 2,
}

public sealed class User
{
    public string Name { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool IsAdmin { get; set; }
    public bool Enabled { get; set; } = true;
    public bool RemoteAccess { get; set; }

    /// <summary>Pastas liberadas e o nível de cada uma. Chave: caminho relativo ("" = raiz).</summary>
    public Dictionary<string, AccessLevel> Folders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nível de acesso a um caminho: vale a pasta liberada mais específica que o contém.</summary>
    public AccessLevel AccessTo(string relativePath)
    {
        if (!Enabled) return AccessLevel.None;
        if (IsAdmin) return AccessLevel.Edit;
        var path = PathRules.Normalize(relativePath);
        AccessLevel result = AccessLevel.None;
        int bestLength = -1;
        foreach (var (folder, level) in Folders)
        {
            var f = PathRules.Normalize(folder);
            bool matches = f.Length == 0 ||
                           path.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                           path.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase);
            if (matches && f.Length > bestLength)
            {
                bestLength = f.Length;
                result = level;
            }
        }
        return result;
    }
}

public sealed class UserRepository
{
    private static readonly Regex NamePattern = new("^[A-Za-z0-9._-]{3,32}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly string _file;
    private readonly object _lock = new();
    private List<User> _users = new();

    public UserRepository(string file)
    {
        _file = file;
        if (File.Exists(file))
        {
            var text = File.ReadAllText(file);
            _users = JsonSerializer.Deserialize<List<User>>(text, Json) ?? new();
        }
    }

    public int Count { get { lock (_lock) return _users.Count; } }

    public User? Find(string name)
    {
        lock (_lock)
            return _users.FirstOrDefault(u => u.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<User> List()
    {
        lock (_lock) return _users.Select(Clone).ToList();
    }

    public User Add(string name, string password, bool isAdmin)
    {
        lock (_lock)
        {
            if (!NamePattern.IsMatch(name ?? ""))
                throw new RuleException("O nome de usuário deve ter de 3 a 32 letras, números, ponto, hífen ou sublinhado.");
            var error = PasswordPolicy.Check(password);
            if (error != null) throw new RuleException(error);
            if (_users.Any(u => u.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new RuleException("Já existe um usuário com esse nome.");
            var user = new User { Name = name!, PasswordHash = PasswordHasher.Hash(password), IsAdmin = isAdmin };
            _users.Add(user);
            Save();
            return Clone(user);
        }
    }

    public void Remove(string name)
    {
        lock (_lock)
        {
            var user = Require(name);
            if (user.IsAdmin && user.Enabled && ActiveAdmins() <= 1)
                throw new RuleException("Não é possível remover o único administrador ativo.");
            _users.Remove(user);
            Save();
        }
    }

    public void SetEnabled(string name, bool enabled)
    {
        lock (_lock)
        {
            var user = Require(name);
            if (!enabled && user.IsAdmin && user.Enabled && ActiveAdmins() <= 1)
                throw new RuleException("Não é possível bloquear o único administrador ativo.");
            user.Enabled = enabled;
            Save();
        }
    }

    public void SetPassword(string name, string password)
    {
        lock (_lock)
        {
            var user = Require(name);
            var error = PasswordPolicy.Check(password);
            if (error != null) throw new RuleException(error);
            user.PasswordHash = PasswordHasher.Hash(password);
            Save();
        }
    }

    public void SetRemoteAccess(string name, bool allowed)
    {
        lock (_lock) { Require(name).RemoteAccess = allowed; Save(); }
    }

    public void SetFolder(string name, string folder, AccessLevel level)
    {
        lock (_lock)
        {
            var user = Require(name);
            var normalized = PathRules.Normalize(folder);
            if (level == AccessLevel.None) user.Folders.Remove(normalized);
            else user.Folders[normalized] = level;
            Save();
        }
    }

    private int ActiveAdmins() => _users.Count(u => u.IsAdmin && u.Enabled);

    private User Require(string name) =>
        _users.FirstOrDefault(u => u.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new RuleException("Usuário não encontrado.");

    private void Save() => Atomic.WriteAllText(_file, JsonSerializer.Serialize(_users, Json));

    private static User Clone(User u) => new()
    {
        Name = u.Name,
        PasswordHash = u.PasswordHash,
        IsAdmin = u.IsAdmin,
        Enabled = u.Enabled,
        RemoteAccess = u.RemoteAccess,
        Folders = new Dictionary<string, AccessLevel>(u.Folders, StringComparer.OrdinalIgnoreCase),
    };
}
