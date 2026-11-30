using System.Security.Cryptography;
using System.Text;

namespace ServidorClock.Core;

/// <summary>Relógio injetável, para os testes controlarem o tempo.</summary>
public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>Erro de permissão: a pessoa não pode fazer a operação pedida.</summary>
public sealed class ForbiddenException : Exception
{
    public ForbiddenException(string message) : base(message) { }
}

/// <summary>Erro de regra de negócio (dados inválidos, nome repetido, etc.).</summary>
public sealed class RuleException : Exception
{
    public RuleException(string message) : base(message) { }
}

/// <summary>Resultado de uma cópia segura de arquivo.</summary>
public sealed record CopyResult(long Length, string Sha256);

/// <summary>Quem copia arquivos para a área de versões. Troca-se nos testes para simular falhas (disco cheio, queda).</summary>
public interface IFileCopier
{
    /// <summary>
    /// Copia origem para destino de forma segura. Devolve null se o arquivo mudou durante a cópia
    /// (ainda está sendo gravado). Nunca deixa um destino parcial: ou existe inteiro, ou não existe.
    /// </summary>
    CopyResult? Copy(string source, string destination);
}

public sealed class AtomicFileCopier : IFileCopier
{
    public CopyResult? Copy(string source, string destination)
    {
        var dir = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(dir);
        var temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var before = new FileInfo(source);
            long beforeLength = before.Length;
            long beforeTicks = before.LastWriteTimeUtc.Ticks;

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long copied = 0;
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, read);
                    hash.AppendData(buffer, 0, read);
                    copied += read;
                }
                output.Flush(true);
            }

            var after = new FileInfo(source);
            if (!after.Exists || after.Length != beforeLength || after.LastWriteTimeUtc.Ticks != beforeTicks
                || copied != beforeLength)
            {
                return null; // mudou durante a cópia
            }

            File.Move(temp, destination, overwrite: true);
            return new CopyResult(copied, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }
}

internal static class Atomic
{
    /// <summary>Grava um texto de forma segura: escreve num temporário e troca o arquivo de uma vez.</summary>
    public static void WriteAllText(string path, string content)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new UTF8Encoding(false).GetBytes(content);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    public static string Sha256File(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }
}

/// <summary>Regras para caminhos dentro da pasta compartilhada. Sempre relativos, com "/" e sem "..".</summary>
public static class PathRules
{
    /// <summary>Normaliza um caminho relativo. Recusa "..", caminhos absolutos e letras de unidade.</summary>
    public static string Normalize(string path)
    {
        if (path is null) throw new RuleException("Caminho inválido.");
        var p = path.Replace('\\', '/').Trim();
        if (p.StartsWith('/') && p.Length > 1 && p[1] == '/')
            throw new RuleException("Caminho inválido.");
        if (p.Length >= 2 && p[1] == ':')
            throw new RuleException("Caminho inválido.");
        var parts = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part == ".." || part == "." || part.IndexOf('\0') >= 0)
                throw new RuleException("Caminho inválido.");
        }
        return string.Join('/', parts);
    }

    /// <summary>Junta a raiz com um caminho relativo e garante que o resultado não sai da raiz.</summary>
    public static string Combine(string root, string relative)
    {
        var rel = Normalize(relative);
        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull : rootFull + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase))
            throw new RuleException("Caminho fora da pasta compartilhada.");
        return full;
    }

    /// <summary>A pasta de dados internos não pode ficar dentro da pasta compartilhada (nem o contrário).</summary>
    public static void EnsureSeparate(string shareRoot, string dataRoot)
    {
        var a = Path.GetFullPath(shareRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var b = Path.GetFullPath(dataRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase))
            throw new RuleException("A pasta de dados internos precisa ficar fora da pasta compartilhada.");
    }
}
