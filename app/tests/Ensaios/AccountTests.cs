using ServidorClock.Core;

namespace ServidorClock.Ensaios;

public static class AccountTests
{
    [Case("A1", "Login com usuário e senha corretos funciona")]
    public static void LoginOk(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        var result = s.Service.Login("maria", "senha-da-maria-123");
        Check.True(result.Ok, "login correto deveria funcionar");
        Check.Equal("maria", result.UserName);
        Check.True(!s.Service.Login("maria", "senha-errada-123").Ok, "senha errada deveria falhar");
        Check.True(!s.Service.Login("ninguem", "qualquer-senha-123").Ok, "usuário inexistente deveria falhar");
    }

    [Case("A2", "5 senhas erradas bloqueiam a conta por 15 minutos e o histórico registra")]
    public static void LockoutAfterFiveFailures(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        for (int i = 0; i < 5; i++)
            Check.True(!s.Service.Login("maria", "errada-numero-" + i).Ok, "tentativa errada");

        var blocked = s.Service.Login("maria", "senha-da-maria-123");
        Check.True(!blocked.Ok, "mesmo com a senha certa, a conta deveria estar bloqueada");
        Check.True(blocked.Message.Contains("bloqueada"), "mensagem deveria avisar do bloqueio");

        var failed = s.History.Query(new HistoryFilter { Action = HistoryAction.LoginFailed, User = "maria" });
        Check.True(failed.Count >= 5, "as tentativas deveriam estar no histórico");
        Check.Equal(1, s.History.Query(new HistoryFilter { Action = HistoryAction.LoginLocked }).Count, "um registro de bloqueio");

        env.Clock.Advance(TimeSpan.FromMinutes(14));
        Check.True(!s.Service.Login("maria", "senha-da-maria-123").Ok, "aos 14 minutos ainda bloqueada");
        env.Clock.Advance(TimeSpan.FromMinutes(2));
        Check.True(s.Service.Login("maria", "senha-da-maria-123").Ok, "após 15 minutos o acesso volta");
    }

    [Case("A3", "Bloquear um usuário conectado nega o acesso imediatamente")]
    public static void BlockDeniesImmediately(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        s.Service.AddUser("admin", "ana", "senha-da-ana-1234", isAdmin: true);
        Check.Equal(0, s.Service.ListTrash("maria").Count);

        s.Service.SetEnabled("admin", "maria", false);
        s.Service.SetEnabled("admin", "ana", false);

        Check.Throws<ForbiddenException>(() => s.Service.ListTrash("maria"), "usuário bloqueado não deveria operar.");
        Check.Throws<ForbiddenException>(() => s.Service.ListUsers("ana"), "administrador bloqueado não deveria operar.");
        var login = s.Service.Login("maria", "senha-da-maria-123");
        Check.True(!login.Ok && login.Message.Contains("bloqueada"), "novo login deveria ser recusado");

        s.Service.SetEnabled("admin", "maria", true);
        Check.True(s.Service.Login("maria", "senha-da-maria-123").Ok, "desbloqueada, volta a entrar");
    }

    [Case("A4", "Remover um usuário mantém os arquivos e o histórico dele")]
    public static void RemoveUserKeepsFiles(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        env.Write("projeto/relatorio.txt", "conteúdo da maria");
        s.Sync.Reconcile();

        s.Service.RemoveUser("admin", "maria");

        Check.True(env.Exists("projeto/relatorio.txt"), "arquivo deveria continuar na pasta");
        Check.Equal("conteúdo da maria", env.Read("projeto/relatorio.txt"));
        Check.Equal(1, s.Versions.VersionsOf("projeto/relatorio.txt").Count, "versão deveria continuar");
        Check.True(s.History.Query(new HistoryFilter { User = "maria" }).Any(e => e.Action == HistoryAction.Created),
            "histórico da maria deveria continuar");
        Check.True(!s.Service.Login("maria", "senha-da-maria-123").Ok, "não deveria mais entrar");
    }

    [Case("A5", "Usuário comum não consegue usar nenhuma função de administrador")]
    public static void NonAdminIsDenied(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        Check.Throws<ForbiddenException>(() => s.Service.ListUsers("maria"));
        Check.Throws<ForbiddenException>(() => s.Service.AddUser("maria", "novo", "senha-do-novo-123"));
        Check.Throws<ForbiddenException>(() => s.Service.RemoveUser("maria", "joao"));
        Check.Throws<ForbiddenException>(() => s.Service.SetEnabled("maria", "joao", false));
        Check.Throws<ForbiddenException>(() => s.Service.SetPassword("maria", "joao", "outra-senha-1234"));
        Check.Throws<ForbiddenException>(() => s.Service.SetRemoteAccess("maria", "maria", true));
        Check.Throws<ForbiddenException>(() => s.Service.SetFolder("maria", "maria", "", AccessLevel.Edit));
        Check.Throws<ForbiddenException>(() => s.Service.ListHistory("maria"));
        Check.Throws<ForbiddenException>(() => s.Service.ListVersions("maria", "a.txt"));
        Check.Throws<ForbiddenException>(() => s.Service.RestoreVersion("maria", "x"));
        Check.Throws<ForbiddenException>(() => s.Service.EmptyTrash("maria"));
        Check.Throws<ForbiddenException>(() => s.Service.PurgeVersion("maria", "x"));
        Check.Throws<ForbiddenException>(() => s.Service.ListUsers("quem-nao-existe"), "quem não existe também é recusado");
    }

    [Case("A6", "Pasta somente leitura: o usuário só tem nível de leitura, nunca de edição")]
    public static void ReadOnlyFolder(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        s.Service.SetFolder("admin", "maria", "Contratos", AccessLevel.Read);
        s.Service.SetFolder("admin", "maria", "Financeiro", AccessLevel.Edit);
        s.Service.SetFolder("admin", "maria", "Financeiro/Sigiloso", AccessLevel.Read);

        Check.Equal(AccessLevel.Read, s.Service.AccessTo("maria", "Contratos/a.docx"));
        Check.Equal(AccessLevel.Edit, s.Service.AccessTo("maria", "Financeiro/2026/b.xlsx"));
        Check.Equal(AccessLevel.Read, s.Service.AccessTo("maria", "Financeiro/Sigiloso/c.pdf"), "a pasta mais específica vale");
        Check.Equal(AccessLevel.Edit, s.Service.AccessTo("maria", "financeiro/outra/d.txt"), "maiúsculas e minúsculas não importam");
    }

    [Case("A7", "Pasta não liberada: sem acesso (inclusive conta bloqueada)")]
    public static void FolderNotGranted(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        s.Service.SetFolder("admin", "maria", "Vendas", AccessLevel.Edit);
        Check.Equal(AccessLevel.None, s.Service.AccessTo("maria", "RH/folha.xlsx"));
        Check.Equal(AccessLevel.None, s.Service.AccessTo("maria", "VendasExtras/x.txt"), "prefixo parecido não conta");
        Check.Equal(AccessLevel.None, s.Service.AccessTo("joao", "Vendas/a.txt"), "outro usuário não herda");
        Check.Equal(AccessLevel.Edit, s.Service.AccessTo("admin", "RH/folha.xlsx"), "administrador acessa tudo");

        s.Service.SetFolder("admin", "maria", "Vendas", AccessLevel.None);
        Check.Equal(AccessLevel.None, s.Service.AccessTo("maria", "Vendas/a.txt"), "acesso removido");

        s.Service.SetFolder("admin", "maria", "", AccessLevel.Read);
        s.Service.SetEnabled("admin", "maria", false);
        Check.Equal(AccessLevel.None, s.Service.AccessTo("maria", "qualquer/coisa.txt"), "conta bloqueada não acessa nada");
    }

    [Case("A8", "Acesso remoto negado a quem não foi liberado; a rede local continua funcionando")]
    public static void RemoteAccessPerUser(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        var remote = s.Service.Login("maria", "senha-da-maria-123", remote: true);
        Check.True(!remote.Ok, "sem liberação, o acesso remoto deveria falhar");
        Check.True(s.Service.Login("maria", "senha-da-maria-123", remote: false).Ok, "pela rede local ela continua entrando");
        Check.True(s.Service.Login("admin", "senha-de-teste-123", remote: true).Ok, "administrador acessa de fora");

        s.Service.SetRemoteAccess("admin", "maria", true);
        Check.True(s.Service.Login("maria", "senha-da-maria-123", remote: true).Ok, "liberada, entra de fora");
        s.Service.SetRemoteAccess("admin", "maria", false);
        Check.True(!s.Service.Login("maria", "senha-da-maria-123", remote: true).Ok, "retirada a liberação, volta a falhar");
    }

    [Case("A9", "Não deixa o sistema sem administrador e impede auto-bloqueio")]
    public static void LastAdminProtected(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        Check.Throws<RuleException>(() => s.Service.RemoveUser("admin", "admin"), "não remove a própria conta.");
        Check.Throws<RuleException>(() => s.Service.SetEnabled("admin", "admin", false), "não bloqueia a própria conta.");

        s.Service.AddUser("admin", "ana", "senha-da-ana-1234", isAdmin: true);
        s.Service.RemoveUser("ana", "admin"); // agora existe outro administrador
        Check.Throws<RuleException>(() => s.Users.Remove("ana"), "o único administrador não pode ser removido.");
        Check.Throws<RuleException>(() => s.Users.SetEnabled("ana", false), "o único administrador não pode ser bloqueado.");
    }

    [Case("A10", "Regras de nome de usuário e de senha")]
    public static void NameAndPasswordRules(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        Check.Throws<RuleException>(() => s.Service.AddUser("admin", "novo", "curta123"), "senha de 8 caracteres.");
        Check.Throws<RuleException>(() => s.Service.AddUser("admin", "novo", "123456789"), "senha de 9 caracteres.");
        s.Service.AddUser("admin", "novo", "1234567890");
        Check.Throws<RuleException>(() => s.Service.AddUser("admin", "NOVO", "outra-senha-123"), "nome repetido (sem diferenciar maiúsculas).");
        Check.Throws<RuleException>(() => s.Service.AddUser("admin", "a", "senha-valida-123"), "nome curto demais.");
        Check.Throws<RuleException>(() => s.Service.AddUser("admin", "nome com espaço", "senha-valida-123"), "nome com espaço.");
        Check.Throws<RuleException>(() => s.Service.AddUser("admin", "..\\hack", "senha-valida-123"), "nome com barra.");
        Check.Throws<ForbiddenException>(() => s.Service.CreateFirstAdmin("outro", "senha-valida-123"), "a configuração inicial só roda uma vez.");
    }

    [Case("S4", "Nenhuma senha em texto puro no disco, no histórico ou nos registros")]
    public static void NoPlainTextPasswords(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        const string leaked = "SegredoQueNaoPodeVazar123";
        s.Service.Login("maria", leaked);
        s.Service.AddUser("admin", "teste", leaked + "x");
        s.Service.SetPassword("admin", "teste", leaked + "y");

        foreach (var file in Directory.EnumerateFiles(env.Data, "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Check.True(!text.Contains("SegredoQueNaoPodeVazar"), $"senha encontrada em {Path.GetFileName(file)}");
            Check.True(!text.Contains("senha-da-maria-123") && !text.Contains("senha-de-teste-123"),
                $"senha de cadastro encontrada em {Path.GetFileName(file)}");
        }
        var users = File.ReadAllText(Path.Combine(env.Data, "users.json"));
        Check.True(users.Contains("pbkdf2-sha256$"), "senhas deveriam estar protegidas por hash");
        Check.True(PasswordHasher.Hash("mesma-senha-123") != PasswordHasher.Hash("mesma-senha-123"), "cada hash usa um sal diferente");
        Check.True(PasswordHasher.Verify("mesma-senha-123", PasswordHasher.Hash("mesma-senha-123")), "o hash confere");
        Check.True(!PasswordHasher.Verify("outra-senha-123", PasswordHasher.Hash("mesma-senha-123")), "senha diferente não confere");
        Check.True(!PasswordHasher.Verify("x", "lixo"), "hash inválido não quebra");
    }

    [Case("S5", "Caminhos com '..', unidades e caminhos absolutos são recusados")]
    public static void PathTraversalRejected(Env env)
    {
        foreach (var bad in new[] { "../segredo.txt", "..\\segredo.txt", "pasta/../../x", "C:\\Windows\\x", "c:/x", "//servidor/x", "a/./b" })
            Check.Throws<RuleException>(() => PathRules.Normalize(bad), $"'{bad}' deveria ser recusado.");
        Check.Throws<RuleException>(() => PathRules.Combine(env.Share, "../dados/users.json"), "não sai da pasta compartilhada.");
        Check.Equal("Financeiro/2026/a.txt", PathRules.Normalize("\\Financeiro\\2026\\\\a.txt"), "barras são normalizadas");
        var inside = PathRules.Combine(env.Share, "Financeiro/2026/a.txt");
        Check.True(inside.StartsWith(Path.GetFullPath(env.Share)), "caminho normal fica dentro da pasta");
    }

    [Case("S6", "A área interna de versões e lixeira fica fora da pasta compartilhada")]
    public static void InternalDataOutsideShare(Env env)
    {
        var s = env.Build();
        Check.True(!Path.GetFullPath(s.Versions.BlobPath("x")).StartsWith(Path.GetFullPath(env.Share)),
            "as cópias não podem ficar dentro do compartilhamento");
        var dentro = Path.Combine(env.Share, "dados-internos");
        Check.Throws<RuleException>(() => PathRules.EnsureSeparate(env.Share, dentro), "dados dentro do compartilhamento.");
        Check.Throws<RuleException>(() => PathRules.EnsureSeparate(dentro, env.Share), "compartilhamento dentro dos dados.");
        Check.Throws<RuleException>(() => PathRules.EnsureSeparate(env.Share, env.Share), "mesma pasta.");
    }
}
