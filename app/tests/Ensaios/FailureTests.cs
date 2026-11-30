using ServidorClock.Core;

namespace ServidorClock.Ensaios;

/// <summary>Testes de falha: queda no meio de uma operação, disco cheio, arquivos adulterados.</summary>
public static class FailureTests
{
    [Case("E5", "Falha no meio da restauração não deixa arquivo parcial nem tira o item da lixeira")]
    public static void CrashDuringRestore(Env env)
    {
        var copier = new FailingCopier();
        var actor = new FixedActor { Name = "maria" };
        var s = env.Build(copier: copier, resolver: actor); s.SeedUsers();
        env.Write("a.txt", "conteúdo precioso");
        s.Sync.Reconcile();
        env.Delete("a.txt");
        s.Sync.Reconcile();
        var trash = s.Service.ListTrash("admin").Single();

        copier.ShouldFail = (_, _) => true; // a próxima cópia (a da restauração) falha
        Check.Throws<IOException>(() => s.Service.RestoreFromTrash("admin", trash.Id), "a restauração deveria falhar.");

        Check.True(!env.Exists("a.txt"), "nenhum arquivo parcial com o nome final");
        Check.Equal(1, s.Service.ListTrash("admin").Count, "o item continua na lixeira");
        Check.Equal(0, s.History.Query(new HistoryFilter { Action = HistoryAction.Restored }).Count, "nada de 'restaurado' no histórico");
        Check.Equal(0, s.Versions.Verify(deep: true).Count, "a cópia guardada continua íntegra");
        var leftovers = Directory.EnumerateFiles(env.Share).Select(Path.GetFileName).ToList();
        Check.True(leftovers.All(f => SyncIgnored(f!)), "o que sobrou é ignorado pela varredura");
        var r = s.Sync.Reconcile();
        Check.Equal(0, r.Created, "sobras não viram arquivos");

        copier.ShouldFail = (_, _) => false; // tenta de novo
        s.Service.RestoreFromTrash("admin", trash.Id);
        Check.Equal("conteúdo precioso", env.Read("a.txt"), "na segunda tentativa funciona");
    }

    [Case("E6", "Histórico com a última linha cortada por uma queda continua legível")]
    public static void TruncatedHistory(Env env)
    {
        var file = Path.Combine(env.Data, "history.jsonl");
        var log = new HistoryLog(file, env.Clock);
        log.Append("maria", HistoryAction.Created, "a.txt");
        log.Append("maria", HistoryAction.Modified, "a.txt");
        log.Append("maria", HistoryAction.Deleted, "a.txt");
        File.AppendAllText(file, "{\"Id\":4,\"TimeUtc\":\"2026-11-30T12:00");   // linha cortada no meio

        var reopened = new HistoryLog(file, env.Clock);
        Check.Equal(3, reopened.Query().Count, "as 3 entradas inteiras continuam");
        var added = reopened.Append("joao", HistoryAction.Created, "b.txt");
        Check.Equal(4L, added.Id, "o próximo número segue a sequência");
        var all = new HistoryLog(file, env.Clock).Query();
        Check.Equal(4, all.Count, "a nova entrada foi gravada em linha própria");
        Check.Equal("joao", all[0].User);
    }

    [Case("E7", "Interrupções repetidas durante a cópia: nenhum arquivo corrompido, nada duplicado")]
    public static void RepeatedInterruptions(Env env)
    {
        var copier = new FailingCopier { ShouldFail = (_, n) => n % 3 == 0 };
        var s = env.Build(copier: copier);
        var expected = new Dictionary<string, string>();
        for (int i = 0; i < 20; i++)
        {
            var name = $"dados/arquivo{i}.txt";
            expected[name] = $"conteúdo {i}";
            env.Write(name, expected[name]);
        }

        for (int pass = 0; pass < 30; pass++) s.Sync.Reconcile(); // 20+ passadas com falhas pelo caminho

        copier.ShouldFail = (_, _) => false;
        s.Sync.Reconcile();

        foreach (var (name, content) in expected)
        {
            var versions = s.Versions.VersionsOf(name);
            Check.Equal(1, versions.Count, $"uma versão só: {name}");
            Check.Equal(content, File.ReadAllText(s.Versions.BlobPath(versions[0].Id)), $"conteúdo: {name}");
        }
        Check.Equal(0, s.Versions.Verify(deep: true).Count, "todas as cópias íntegras");

        // Na simulação a "queda" deixa temporários pela metade na área de cópias; a limpeza da partida os remove.
        var blobDir = Path.GetDirectoryName(s.Versions.BlobPath("x"))!;
        int sobras = Directory.EnumerateFiles(blobDir).Count(f => f.Contains(".tmp-"));
        Check.True(sobras > 0, "a simulação deixou sobras de cópia pela metade");
        Check.Equal(sobras, s.Versions.CleanOrphans(), "a limpeza remove exatamente as sobras");
        Check.Equal(0, s.Versions.CleanOrphans(), "e depois não resta nada");
        Check.Equal(0, s.Versions.Verify(deep: true).Count, "as cópias registradas não foram tocadas");
        Check.Equal(20, s.History.Query(new HistoryFilter { Action = HistoryAction.Created, Limit = 1000 }).Count, "um 'criado' por arquivo");
    }

    [Case("E8", "Disco cheio: erro registrado uma vez, sem cópia parcial, os outros arquivos seguem")]
    public static void DiskFull(Env env)
    {
        // Disco cheio de verdade: a gravação falha, e o copiador real apaga o que gravou pela metade.
        var copier = new FailingCopier { ShouldFail = (src, _) => src.EndsWith("grande.bin"), LeavePartialFile = false };
        var s = env.Build(copier: copier);
        env.Write("pequeno.txt", "cabe no disco");
        env.Write("grande.bin", "não cabe");

        var r1 = s.Sync.Reconcile();
        Check.Equal(1, r1.Created, "o pequeno foi guardado");
        Check.Equal(1, r1.Errors, "o grande deu erro");
        Check.Equal(0, s.Versions.VersionsOf("grande.bin").Count, "sem versão do grande");
        Check.Equal(0, s.Versions.CleanOrphans() , "nenhuma cópia parcial ficou");

        s.Sync.Reconcile();
        s.Sync.Reconcile();
        var alerts = s.History.Query(new HistoryFilter { Action = HistoryAction.IntegrityAlert });
        Check.Equal(1, alerts.Count, "o alerta aparece uma vez, não a cada varredura");
        Check.True(alerts[0].Path == "grande.bin", "alerta aponta o arquivo");

        copier.ShouldFail = (_, _) => false; // abriu espaço
        var r2 = s.Sync.Reconcile();
        Check.Equal(1, r2.Created, "o grande agora foi guardado");
        Check.Equal(0, r2.Errors);
    }

    [Case("E9", "Cópias sem registro (sobras de uma queda) são limpas; cópia ausente é detectada")]
    public static void OrphansAndMissingBlobs(Env env)
    {
        var s = env.Build();
        env.Write("a.txt", "dado");
        s.Sync.Reconcile();
        var v = s.Versions.Latest("a.txt")!;
        var blobDir = Path.GetDirectoryName(s.Versions.BlobPath("x"))!;
        File.WriteAllText(Path.Combine(blobDir, "orfa-de-uma-queda"), "sobra");

        Check.Equal(1, s.Versions.CleanOrphans(), "uma órfã removida");
        Check.True(File.Exists(s.Versions.BlobPath(v.Id)), "a cópia registrada não é tocada");
        Check.Equal(0, s.Versions.Verify().Count, "tudo certo");

        File.Delete(s.Versions.BlobPath(v.Id));
        var problems = s.Versions.Verify();
        Check.Equal(1, problems.Count, "cópia ausente detectada");
        Check.Throws<RuleException>(() => s.Versions.RestoreTo(v.Id, env.FullPath("restaurado.txt")), "restaurar sem a cópia dá erro claro.");
        Check.True(!env.Exists("restaurado.txt"), "e não cria arquivo");
    }

    [Case("E10", "Cópia adulterada é detectada e nunca é entregue como restauração")]
    public static void CorruptedBlobDetected(Env env)
    {
        var s = env.Build();
        env.Write("a.txt", "conteúdo original");
        s.Sync.Reconcile();
        var v = s.Versions.Latest("a.txt")!;

        // adultera a cópia guardada mantendo o tamanho: só a checagem profunda percebe
        File.WriteAllBytes(s.Versions.BlobPath(v.Id), new byte[v.Length]);
        Check.Equal(v.Length, new FileInfo(s.Versions.BlobPath(v.Id)).Length, "mesmo tamanho");

        Check.Equal(0, s.Versions.Verify(deep: false).Count, "a checagem rápida (só tamanho) não percebe");
        Check.Equal(1, s.Versions.Verify(deep: true).Count, "a checagem profunda (SHA-256) percebe");
        var ex = Check.Throws<RuleException>(() => s.Versions.RestoreTo(v.Id, env.FullPath("saida.txt")));
        Check.True(ex.Message.Contains("corrompida"), "mensagem fala em corrupção");
        Check.True(!env.Exists("saida.txt"), "nada foi entregue ao usuário");
        Check.Equal(1, Directory.EnumerateFiles(env.Share).Count(f => !SyncIgnored(Path.GetFileName(f))), "só o arquivo original está na pasta");
    }

    [Case("E11", "Na partida, o sistema limpa sobras de queda e registra alerta de cópia ausente")]
    public static void StartupChecks(Env env)
    {
        var s = env.Build(); s.SeedUsers();
        env.Write("a.txt", "dado importante");
        s.Sync.Reconcile();
        var v = s.Versions.Latest("a.txt")!;
        var blobDir = Path.GetDirectoryName(s.Versions.BlobPath("x"))!;

        var clean = s.Service.RunStartupChecks();
        Check.Equal(0, clean.OrphansRemoved + clean.Problems.Count, "sem problemas, sem alertas");
        Check.Equal(0, s.History.Query(new HistoryFilter { Action = HistoryAction.IntegrityAlert }).Count);

        File.WriteAllText(Path.Combine(blobDir, "restos.tmp-abc"), "pela metade");
        File.Delete(s.Versions.BlobPath(v.Id));
        var report = s.Service.RunStartupChecks();
        Check.Equal(1, report.OrphansRemoved, "sobra removida");
        Check.Equal(1, report.Problems.Count, "cópia ausente detectada");
        Check.Equal(2, s.History.Query(new HistoryFilter { Action = HistoryAction.IntegrityAlert }).Count, "dois alertas no histórico");
    }

    private static bool SyncIgnored(string name) => ShareSynchronizer.IsIgnored(name);
}
