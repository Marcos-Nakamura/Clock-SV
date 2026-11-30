using System.Security.Cryptography;
using System.Text;
using ServidorClock.Core;

namespace ServidorClock.Ensaios;

public static class FileTests
{
    private static string Sha(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string BlobText(Stack s, VersionRecord v) => File.ReadAllText(s.Versions.BlobPath(v.Id));

    [Case("F1", "Criar, alterar, renomear e apagar aparecem no histórico com usuário, data e hora")]
    public static void HistoryRecordsEverything(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor);

        var t0 = env.Clock.UtcNow;
        env.Write("a.txt", "primeira versão");
        var r1 = s.Sync.Reconcile();
        Check.Equal(1, r1.Created, "criado");

        env.Clock.Advance(TimeSpan.FromMinutes(5));
        var t1 = env.Clock.UtcNow;
        env.Write("a.txt", "segunda versão, maior");
        var r2 = s.Sync.Reconcile();
        Check.Equal(1, r2.Modified, "alterado");

        env.Clock.Advance(TimeSpan.FromMinutes(5));
        var t2 = env.Clock.UtcNow;
        File.Move(env.FullPath("a.txt"), env.FullPath("b.txt"));
        var r3 = s.Sync.Reconcile();
        Check.Equal(1, r3.Renamed, "renomeado");
        Check.Equal(0, r3.Created + r3.Deleted, "renomear não é criar nem apagar");
        Check.Equal(2, s.Versions.VersionsOf("b.txt").Count, "versões acompanham o novo nome");
        Check.Equal(0, s.Versions.VersionsOf("a.txt").Count, "nada ficou no nome antigo");

        env.Clock.Advance(TimeSpan.FromMinutes(5));
        var t3 = env.Clock.UtcNow;
        env.Delete("b.txt");
        var r4 = s.Sync.Reconcile();
        Check.Equal(1, r4.Deleted, "apagado");

        var entries = s.History.Query().Reverse().ToList(); // do mais antigo ao mais novo
        Check.Equal(4, entries.Count, "quatro registros");
        Check.Equal(HistoryAction.Created, entries[0].Action);
        Check.Equal(HistoryAction.Modified, entries[1].Action);
        Check.Equal(HistoryAction.Renamed, entries[2].Action);
        Check.Equal(HistoryAction.Deleted, entries[3].Action);
        Check.Equal("de a.txt", entries[2].Details, "detalhe da renomeação");
        Check.True(entries.All(e => e.User == "maria"), "todos com o usuário correto");
        Check.Equal(t0, entries[0].TimeUtc, "data e hora do primeiro");
        Check.Equal(t1, entries[1].TimeUtc);
        Check.Equal(t2, entries[2].TimeUtc);
        Check.Equal(t3, entries[3].TimeUtc);
        Check.Equal("a.txt", entries[0].Path);
        Check.Equal("b.txt", entries[2].Path);
    }

    [Case("F2", "Sobrescrever 3 vezes mantém as 2 versões anteriores")]
    public static void OverwriteKeepsPreviousVersions(Env env)
    {
        var s = env.Build();
        env.Write("doc.txt", "versão 1");
        s.Sync.Reconcile();
        env.Clock.Advance(TimeSpan.FromMinutes(1));
        env.Write("doc.txt", "versão 2");
        s.Sync.Reconcile();
        env.Clock.Advance(TimeSpan.FromMinutes(1));
        env.Write("doc.txt", "versão 3");
        s.Sync.Reconcile();

        var versions = s.Versions.VersionsOf("doc.txt"); // mais nova primeiro
        Check.Equal(3, versions.Count, "três versões");
        Check.Equal("versão 3", BlobText(s, versions[0]));
        Check.Equal("versão 2", BlobText(s, versions[1]));
        Check.Equal("versão 1", BlobText(s, versions[2]));
        Check.Equal("versão 3", env.Read("doc.txt"), "o arquivo atual é a versão 3");
    }

    [Case("F3", "Apagar manda para a lixeira com conteúdo idêntico ao original")]
    public static void DeleteGoesToTrash(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        const string content = "contrato importante, com acentuação: ção ã é";
        env.Write("contrato.txt", content);
        s.Sync.Reconcile();
        env.Clock.Advance(TimeSpan.FromMinutes(2));
        env.Delete("contrato.txt");
        s.Sync.Reconcile();

        var mine = s.Service.ListTrash("maria");
        Check.Equal(1, mine.Count, "item na lixeira da maria");
        Check.Equal("contrato.txt", mine[0].Path);
        Check.Equal("maria", mine[0].DeletedBy);
        Check.Equal(1, s.Service.ListTrash("admin").Count, "administrador também vê");

        var version = s.Versions.GetVersion(mine[0].LastVersionId)!;
        Check.Equal(Sha(content), version.Sha256, "hash registrado igual ao original");
        Check.Equal(Sha(content), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(s.Versions.BlobPath(version.Id)))).ToLowerInvariant(),
            "conteúdo guardado igual ao original");
    }

    [Case("F4", "Usuário comum não consegue esvaziar a lixeira nem eliminar versões")]
    public static void UserCannotTouchTrash(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        env.Write("a.txt", "dados");
        s.Sync.Reconcile();
        var versionId = s.Versions.Latest("a.txt")!.Id;
        env.Delete("a.txt");
        s.Sync.Reconcile();

        Check.Throws<ForbiddenException>(() => s.Service.EmptyTrash("maria"));
        Check.Throws<ForbiddenException>(() => s.Service.PurgeVersion("maria", versionId));
        Check.Equal(1, s.Versions.ListTrash().Count, "o item continua na lixeira");
        Check.True(File.Exists(s.Versions.BlobPath(versionId)), "a cópia continua no disco");
    }

    [Case("F5", "Um usuário não vê nem restaura o que outro apagou")]
    public static void UsersSeeOnlyTheirOwnTrash(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        s.Service.SetFolder("admin", "maria", "", AccessLevel.Edit);
        s.Service.SetFolder("admin", "joao", "", AccessLevel.Edit);
        env.Write("da-maria.txt", "arquivo da maria");
        env.Write("do-joao.txt", "arquivo do joão");
        s.Sync.Reconcile();

        env.Delete("da-maria.txt");
        actor.Name = "maria";
        s.Sync.Reconcile();
        env.Delete("do-joao.txt");
        actor.Name = "joao";
        s.Sync.Reconcile();

        var mariaView = s.Service.ListTrash("maria");
        var joaoView = s.Service.ListTrash("joao");
        Check.Equal(1, mariaView.Count);
        Check.Equal("da-maria.txt", mariaView[0].Path);
        Check.Equal(1, joaoView.Count);
        Check.Equal("do-joao.txt", joaoView[0].Path);

        Check.Throws<RuleException>(() => s.Service.RestoreFromTrash("joao", mariaView[0].Id), "não pode restaurar o de outro.");
        Check.True(!env.Exists("da-maria.txt"), "nada foi restaurado");

        s.Service.RestoreFromTrash("maria", mariaView[0].Id);
        Check.Equal("arquivo da maria", env.Read("da-maria.txt"), "ela restaura o que é dela");
    }

    [Case("F6", "Administrador restaura qualquer arquivo e versão; nome existente vira nome novo")]
    public static void AdminRestores(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        env.Write("doc.txt", "versão 1");
        s.Sync.Reconcile();
        env.Clock.Advance(TimeSpan.FromMinutes(1));
        env.Write("doc.txt", "versão 2");
        s.Sync.Reconcile();

        var v1 = s.Service.ListVersions("admin", "doc.txt").Last(); // a mais antiga
        var restored = s.Service.RestoreVersion("admin", v1.Id);
        Check.Equal("doc (restaurado).txt", restored, "o nome 'doc.txt' já existe");
        Check.Equal("versão 1", env.Read(restored), "conteúdo da versão 1");
        Check.Equal("versão 2", env.Read("doc.txt"), "o arquivo atual não foi sobrescrito");
        var restoredAgain = s.Service.RestoreVersion("admin", v1.Id);
        Check.Equal("doc (restaurado 2).txt", restoredAgain, "segunda restauração ganha outro nome");

        // restaurar da lixeira, no lugar de origem
        env.Write("lixo.txt", "apagado por engano");
        s.Sync.Reconcile();
        env.Delete("lixo.txt");
        s.Sync.Reconcile();
        var trash = s.Service.ListTrash("admin").Single(t => t.Path == "lixo.txt");
        var back = s.Service.RestoreFromTrash("admin", trash.Id);
        Check.Equal("lixo.txt", back);
        Check.Equal("apagado por engano", env.Read("lixo.txt"));
        Check.True(s.Service.ListTrash("admin").All(t => t.Path != "lixo.txt"), "saiu da lixeira");

        // o histórico registra a restauração e uma nova varredura não duplica nada
        var createdBefore = s.History.Query(new HistoryFilter { Action = HistoryAction.Created }).Count;
        var versionsBefore = s.Versions.VersionsOf("lixo.txt").Count;
        s.Sync.Reconcile();
        Check.Equal(createdBefore, s.History.Query(new HistoryFilter { Action = HistoryAction.Created }).Count, "sem 'criado' duplicado");
        Check.Equal(versionsBefore, s.Versions.VersionsOf("lixo.txt").Count, "sem versão duplicada");
        Check.True(s.History.Query(new HistoryFilter { Action = HistoryAction.Restored }).Count >= 3, "restaurações registradas");
    }

    [Case("F7", "Limpeza automática só elimina o que passou de 30 dias e nunca a cópia atual")]
    public static void RetentionRules(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();

        // arquivo apagado: some só depois de 30 dias
        env.Write("apagado.txt", "vai para a lixeira");
        s.Sync.Reconcile();
        env.Delete("apagado.txt");
        s.Sync.Reconcile();
        var apagadoVersion = s.Versions.Latest("apagado.txt")!;

        // arquivo vivo que nunca mais é alterado: precisa manter a cópia mesmo com mais de 30 dias
        env.Write("parado.txt", "ninguém mexe");
        s.Sync.Reconcile();

        // arquivo com versão antiga
        env.Write("mudou.txt", "v1");
        s.Sync.Reconcile();
        env.Clock.Advance(TimeSpan.FromDays(1));
        env.Write("mudou.txt", "v2");
        s.Sync.Reconcile();

        env.Clock.Advance(TimeSpan.FromDays(28)); // 29 dias após a exclusão
        s.Service.RunMaintenance();
        Check.Equal(1, s.Versions.ListTrash().Count, "aos 29 dias ainda está na lixeira");
        Check.True(File.Exists(s.Versions.BlobPath(apagadoVersion.Id)), "a cópia ainda existe");

        env.Clock.Advance(TimeSpan.FromDays(2)); // 31 dias
        var result = s.Service.RunMaintenance();
        Check.Equal(0, s.Versions.ListTrash().Count, "aos 31 dias saiu da lixeira");
        Check.True(!File.Exists(s.Versions.BlobPath(apagadoVersion.Id)), "a cópia foi eliminada");
        Check.True(result.TrashRemoved == 1 && result.VersionsRemoved >= 2, "contagens da limpeza");

        Check.Equal(1, s.Versions.VersionsOf("parado.txt").Count, "a cópia do arquivo parado continua");
        Check.Equal(1, s.Versions.VersionsOf("mudou.txt").Count, "só a versão atual de mudou.txt sobrou");
        Check.Equal("v2", BlobText(s, s.Versions.Latest("mudou.txt")!), "e é a versão certa");
        Check.Equal(0, s.Versions.Verify(deep: true).Count, "tudo íntegro depois da limpeza");

        // se agora apagarem o arquivo parado, ainda há o que recuperar
        env.Delete("parado.txt");
        s.Sync.Reconcile();
        Check.Equal(1, s.Versions.ListTrash().Count(t => t.Path == "parado.txt"), "recuperável mesmo após 31 dias parado");
    }

    [Case("F8", "Administrador esvazia a lixeira; usuário comum não tem essa opção")]
    public static void AdminEmptiesTrash(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        env.Write("x.txt", "x");
        env.Write("y.txt", "y");
        s.Sync.Reconcile();
        env.Delete("x.txt"); env.Delete("y.txt");
        s.Sync.Reconcile();
        Check.Equal(2, s.Versions.ListTrash().Count);

        Check.Throws<ForbiddenException>(() => s.Service.EmptyTrash("maria"));
        Check.Equal(2, s.Versions.ListTrash().Count, "nada mudou");

        var result = s.Service.EmptyTrash("admin");
        Check.Equal(2, result.TrashRemoved);
        Check.Equal(0, s.Versions.ListTrash().Count);
        Check.Equal(0, s.Versions.Verify(deep: true).Count, "sem registros quebrados");
        Check.Equal(0, s.Versions.CleanOrphans(), "sem arquivos sobrando");
        Check.True(s.History.Query(new HistoryFilter { Action = HistoryAction.TrashEmptied }).Count == 1, "ação registrada");
    }

    [Case("F10", "Nomes com acento, espaço, símbolos e caminhos longos funcionam do início ao fim")]
    public static void SpecialNames(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        // Caminho longo, mas abaixo de 260 caracteres no total (limite clássico do Windows, que depende de uma opção
        // do sistema para ser ultrapassado). Acima disso o teste entra no nível 2, direto no PC servidor.
        const string fileInDeep = "/arquivo-no-fundo.txt";
        var deepParts = new List<string>();
        while (env.Share.Length + 1 + string.Join("/", deepParts).Length + 21 + fileInDeep.Length < 240)
            deepParts.Add(new string((char)('a' + deepParts.Count % 20), 20));
        var deep = string.Join("/", deepParts);
        var names = new[]
        {
            "Relatório Março 2026 (final) #1.docx",
            "Pasta com espaço/ação — coração.txt",
            "símbolos & % $ @ ! ~ ' .txt",
            deep + "/arquivo-no-fundo.txt",
        };
        foreach (var n in names) env.Write(n, "conteúdo de " + n);
        var r = s.Sync.Reconcile();
        Check.Equal(names.Length, r.Created, "todos criados");
        Check.Equal(0, r.Errors, "sem erros");

        env.Clock.Advance(TimeSpan.FromMinutes(1));
        foreach (var n in names) env.Delete(n);
        Check.Equal(names.Length, s.Sync.Reconcile().Deleted, "todos apagados");

        foreach (var t in s.Service.ListTrash("admin"))
            s.Service.RestoreFromTrash("admin", t.Id);
        foreach (var n in names)
            Check.Equal("conteúdo de " + n, env.Read(n), $"restaurado: {n}");
    }

    [Case("F11", "Simulação de ransomware: os originais continuam recuperáveis e usuários não apagam as versões")]
    public static void RansomwareSimulation(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        var originals = new Dictionary<string, string>();
        for (int i = 0; i < 30; i++)
        {
            var name = $"docs/arquivo{i}.txt";
            originals[name] = $"conteúdo original {i}";
            env.Write(name, originals[name]);
        }
        s.Sync.Reconcile();

        // o "ransomware" criptografa tudo e troca a extensão
        env.Clock.Advance(TimeSpan.FromMinutes(10));
        foreach (var name in originals.Keys)
        {
            File.WriteAllText(env.FullPath(name + ".bloqueado"), "###CRIPTOGRAFADO###" + name);
            File.SetLastWriteTimeUtc(env.FullPath(name + ".bloqueado"), env.Clock.UtcNow.AddMinutes(-1));
            env.Delete(name);
        }
        s.Sync.Reconcile();

        Check.Throws<ForbiddenException>(() => s.Service.EmptyTrash("maria"), "usuário não apaga a lixeira.");
        Check.Throws<ForbiddenException>(() => s.Service.PurgeVersion("maria", s.Versions.ListTrash()[0].LastVersionId));

        // o administrador recupera os 30 originais, idênticos
        foreach (var t in s.Service.ListTrash("admin"))
            s.Service.RestoreFromTrash("admin", t.Id);
        foreach (var (name, content) in originals)
            Check.Equal(content, env.Read(name), $"original recuperado: {name}");
    }

    [Case("F12", "Arquivos temporários (~$, .tmp, Thumbs.db) não são guardados nem entram no histórico")]
    public static void TemporaryFilesIgnored(Env env)
    {
        var s = env.Build();
        env.Write("real.docx", "documento");
        env.Write("~$real.docx", "trava do Word");
        env.Write("rascunho.tmp", "temporário");
        env.Write("Thumbs.db", "miniaturas");
        env.Write("desktop.ini", "config");
        var r = s.Sync.Reconcile();
        Check.Equal(1, r.Created, "só o arquivo real");
        Check.Equal(1, s.History.Query().Count);
        Check.Equal(0, s.Versions.VersionsOf("~$real.docx").Count);
    }

    [Case("F13", "Arquivo ainda sendo gravado espera a próxima varredura")]
    public static void UnsettledFileWaits(Env env)
    {
        var s = env.Build();
        var full = env.Write("grande.bin", "gravando...");
        File.SetLastWriteTimeUtc(full, env.Clock.UtcNow); // acabou de ser modificado
        var first = s.Sync.Reconcile();
        Check.Equal(1, first.Skipped, "adiado");
        Check.Equal(0, s.Versions.VersionsOf("grande.bin").Count, "nenhuma cópia ainda");

        env.Clock.Advance(TimeSpan.FromSeconds(10));
        var second = s.Sync.Reconcile();
        Check.Equal(1, second.Created, "agora foi guardado");

        // e se o arquivo mudar durante a própria cópia, tenta de novo depois
        var flaky = new FailingCopier { ShouldReportUnstable = (_, n) => n == 1 };
        using var env2 = new Env();
        var s2 = env2.Build(copier: flaky);
        env2.Write("mudando.bin", "conteúdo");
        var a = s2.Sync.Reconcile();
        Check.Equal(1, a.Skipped, "instável: adiado");
        Check.Equal(0, s2.Versions.VersionsOf("mudando.bin").Count, "sem versão parcial");
        var b = s2.Sync.Reconcile();
        Check.Equal(1, b.Created, "na segunda tentativa foi guardado");
    }

    [Case("F14", "Varrer duas vezes seguidas não duplica versões nem histórico")]
    public static void ReconcileIsIdempotent(Env env)
    {
        var s = env.Build();
        for (int i = 0; i < 10; i++) env.Write($"p/f{i}.txt", $"conteúdo {i}");
        s.Sync.Reconcile();
        var historyCount = s.History.Query(new HistoryFilter { Limit = 10000 }).Count;
        var second = s.Sync.Reconcile();
        Check.Equal(0, second.Created + second.Modified + second.Deleted + second.Renamed + second.Skipped + second.Errors, "segunda varredura sem mudanças");
        Check.Equal(historyCount, s.History.Query(new HistoryFilter { Limit = 10000 }).Count, "histórico igual");
        for (int i = 0; i < 10; i++) Check.Equal(1, s.Versions.VersionsOf($"p/f{i}.txt").Count);
    }

    [Case("F15", "Reiniciar o sistema mantém usuários, versões, lixeira e histórico")]
    public static void StateSurvivesRestart(Env env)
    {
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(resolver: actor); s.SeedUsers();
        env.Write("fica.txt", "fica");
        env.Write("vai.txt", "vai embora");
        s.Sync.Reconcile();
        env.Delete("vai.txt");
        s.Sync.Reconcile();
        var historyCount = s.History.Query(new HistoryFilter { Limit = 10000 }).Count;

        var s2 = env.Build(resolver: actor); // "reinício"
        Check.True(s2.Service.Login("maria", "senha-da-maria-123").Ok, "usuários persistem");
        Check.Equal(1, s2.Service.ListTrash("admin").Count, "lixeira persiste");
        Check.Equal(1, s2.Versions.VersionsOf("fica.txt").Count, "versões persistem");
        var r = s2.Sync.Reconcile();
        Check.Equal(0, r.Created + r.Modified + r.Deleted + r.Renamed, "nada a corrigir após reiniciar");
        Check.True(s2.History.Query(new HistoryFilter { Limit = 10000 }).Count >= historyCount, "histórico persiste");
    }

    [Case("P3", "Muitos arquivos pequenos: todos guardados com conteúdo idêntico")]
    public static void ManySmallFiles(Env env)
    {
        var s = env.Build();
        const int total = 2000;
        for (int i = 0; i < total; i++) env.Write($"lote/{i % 20}/arq-{i}.txt", $"conteúdo número {i}");
        var r = s.Sync.Reconcile();
        Check.Equal(total, r.Created, "todos criados");
        Check.Equal(0, r.Errors);
        Check.Equal(0, s.Versions.Verify(deep: true).Count, "todas as cópias íntegras");
        for (int i = 0; i < total; i += 97)
        {
            var v = s.Versions.Latest($"lote/{i % 20}/arq-{i}.txt")!;
            Check.Equal(Sha($"conteúdo número {i}"), v.Sha256, $"hash do arquivo {i}");
        }
    }
}
