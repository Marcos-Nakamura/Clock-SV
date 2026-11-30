namespace ServidorClock.Server;

public sealed record ServerConfig(string ShareRoot, string DataRoot, int Port)
{
    public const int DefaultPort = 8480;

    public static ServerConfig? Parse(string[] args, out string? error)
    {
        string? share = null, data = null;
        int port = DefaultPort;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pasta" when i + 1 < args.Length: share = args[++i]; break;
                case "--dados" when i + 1 < args.Length: data = args[++i]; break;
                case "--porta" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out port) || port < 1024 || port > 65535)
                    {
                        error = "A porta precisa ser um número entre 1024 e 65535.";
                        return null;
                    }
                    break;
                default:
                    error = $"Opção não reconhecida: {args[i]}";
                    return null;
            }
        }
        if (string.IsNullOrWhiteSpace(share) || string.IsNullOrWhiteSpace(data))
        {
            error = "Faltou informar a pasta compartilhada (--pasta) e/ou a pasta de dados internos (--dados).";
            return null;
        }
        error = null;
        return new ServerConfig(Path.GetFullPath(share), Path.GetFullPath(data), port);
    }

    public const string Usage = """
        Servidor de Arquivos da Empresa — protótipo

        Uso:
          dotnet run --project src/Server -- --pasta <pasta compartilhada> --dados <pasta de dados internos> [--porta 8480]

        Exemplo (Windows):
          dotnet run --project src/Server -- --pasta "C:\TesteServidor\Compartilhada" --dados "C:\TesteServidor\Dados"

        Depois abra no navegador: http://127.0.0.1:8480
        A pasta de dados internos precisa ficar FORA da pasta compartilhada.
        """;
}
