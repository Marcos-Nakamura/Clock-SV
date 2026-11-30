using System.Reflection;
using ServidorClock.Core;

namespace ServidorClock.Ensaios;

/// <summary>Marca um método como teste. O ID é o do planejamento (ex.: "F2").</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class CaseAttribute : Attribute
{
    public string Id { get; }
    public string Description { get; }
    public CaseAttribute(string id, string description) { Id = id; Description = description; }
}

public sealed class CheckFailedException : Exception
{
    public CheckFailedException(string message) : base(message) { }
}

public static class Check
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new CheckFailedException(message);
    }

    public static void Equal<T>(T expected, T actual, string message = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckFailedException($"{message} (esperado: {expected}; obtido: {actual})".Trim());
    }

    public static T Throws<T>(Action action, string message = "") where T : Exception
    {
        try { action(); }
        catch (T ex) { return ex; }
        catch (Exception ex)
        {
            throw new CheckFailedException($"{message} Esperava {typeof(T).Name}, mas veio {ex.GetType().Name}: {ex.Message}".Trim());
        }
        throw new CheckFailedException($"{message} Esperava {typeof(T).Name}, mas nada foi lançado.".Trim());
    }
}

public sealed class FakeClock : IClock
{
    public DateTime UtcNow { get; set; } = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    public void Advance(TimeSpan span) => UtcNow += span;
}

/// <summary>Um copiador que falha de propósito, para simular disco cheio ou queda no meio da cópia.</summary>
public sealed class FailingCopier : IFileCopier
{
    private readonly IFileCopier _real = new AtomicFileCopier();

    /// <summary>Decide se a cópia falha, dados o arquivo de origem e o número da chamada (começa em 1).</summary>
    public Func<string, int, bool> ShouldFail { get; set; } = (_, _) => false;

    /// <summary>Faz a próxima cópia devolver "o arquivo mudou durante a cópia".</summary>
    public Func<string, int, bool> ShouldReportUnstable { get; set; } = (_, _) => false;

    public bool LeavePartialFile { get; set; } = true;
    public int Calls { get; private set; }

    public CopyResult? Copy(string source, string destination)
    {
        Calls++;
        if (ShouldFail(source, Calls))
        {
            if (LeavePartialFile) File.WriteAllText(destination + ".tmp-parcial", "meio arquivo");
            throw new IOException("Simulação: não há espaço suficiente no disco.");
        }
        if (ShouldReportUnstable(source, Calls)) return null;
        return _real.Copy(source, destination);
    }
}

/// <summary>Ambiente isolado de um teste: pastas temporárias, relógio falso e atalhos para montar o sistema.</summary>
public sealed class Env : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "servidor-clock-ensaio-" + Guid.NewGuid().ToString("N"));
    private int _mtimeCounter;

    public string Share { get; }
    public string Data { get; }
    public FakeClock Clock { get; } = new();

    public Env()
    {
        Share = Path.Combine(_root, "compartilhada");
        Data = Path.Combine(_root, "dados");
        Directory.CreateDirectory(Share);
        Directory.CreateDirectory(Data);
    }

    public Stack Build(IFileCopier? copier = null, IActorResolver? resolver = null) => new(this, copier, resolver);

    /// <summary>Grava um arquivo na pasta compartilhada com data de modificação controlada (cerca de 1 hora antes do "agora", sempre crescente).</summary>
    public string Write(string relative, string content)
    {
        var full = Path.Combine(Share, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        File.SetLastWriteTimeUtc(full, Clock.UtcNow.AddHours(-1).AddSeconds(++_mtimeCounter));
        return full;
    }

    public string WriteBytes(string relative, byte[] content)
    {
        var full = Path.Combine(Share, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        File.SetLastWriteTimeUtc(full, Clock.UtcNow.AddHours(-1).AddSeconds(++_mtimeCounter));
        return full;
    }

    public string FullPath(string relative) => Path.Combine(Share, relative.Replace('/', Path.DirectorySeparatorChar));
    public string Read(string relative) => File.ReadAllText(FullPath(relative));
    public bool Exists(string relative) => File.Exists(FullPath(relative));
    public void Delete(string relative) => File.Delete(FullPath(relative));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}

/// <summary>O sistema montado (usuários, histórico, versões, sincronizador e serviço) sobre as pastas do ambiente.</summary>
public sealed class Stack
{
    public UserRepository Users { get; }
    public HistoryLog History { get; }
    public VersionStore Versions { get; }
    public ShareSynchronizer Sync { get; }
    public AdminService Service { get; }

    public Stack(Env env, IFileCopier? copier, IActorResolver? resolver)
    {
        Users = new UserRepository(Path.Combine(env.Data, "users.json"));
        History = new HistoryLog(Path.Combine(env.Data, "history.jsonl"), env.Clock);
        Versions = new VersionStore(env.Data, env.Clock, copier);
        Sync = new ShareSynchronizer(env.Share, env.Data, Versions, History, env.Clock, resolver);
        Service = new AdminService(Users, History, Versions, Sync, env.Clock);
    }

    /// <summary>Cria um administrador "admin" e um usuário comum "maria", ambos com a senha de teste.</summary>
    public void SeedUsers()
    {
        Service.CreateFirstAdmin("admin", "senha-de-teste-123");
        Service.AddUser("admin", "maria", "senha-da-maria-123");
        Service.AddUser("admin", "joao", "senha-do-joao-123");
    }
}

public sealed class FixedActor : IActorResolver
{
    public string Name { get; set; } = "maria";
    public string Resolve(string relativePath, HistoryAction action) => Name;
}

public static class Runner
{
    public static int Main(string[] args)
    {
        string? filter = args.Length > 0 ? args[0] : null;
        var cases = new List<(string Id, string Description, MethodInfo Method)>();
        foreach (var type in Assembly.GetExecutingAssembly().GetTypes())
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                var attr = method.GetCustomAttribute<CaseAttribute>();
                if (attr != null && (filter == null || attr.Id.StartsWith(filter, StringComparison.OrdinalIgnoreCase)))
                    cases.Add((attr.Id, attr.Description, method));
            }

        int passed = 0, failed = 0;
        var failures = new List<string>();
        foreach (var (id, description, method) in cases.OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
        {
            using var env = new Env();
            try
            {
                method.Invoke(null, new object[] { env });
                passed++;
                Console.WriteLine($"  OK     {id,-4} {description}");
            }
            catch (TargetInvocationException tie)
            {
                failed++;
                var ex = tie.InnerException ?? tie;
                Console.WriteLine($"  FALHOU {id,-4} {description}");
                Console.WriteLine($"         -> {ex.GetType().Name}: {ex.Message}");
                failures.Add(id);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{passed} aprovados, {failed} reprovados, {cases.Count} no total.");
        if (cases.Count == 0) { Console.WriteLine("Nenhum teste encontrado."); return 2; }
        return failed == 0 ? 0 : 1;
    }
}
