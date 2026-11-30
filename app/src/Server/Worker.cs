using ServidorClock.Core;

namespace ServidorClock.Server;

/// <summary>
/// Trabalho em segundo plano: confere o que mudou na pasta compartilhada a cada poucos segundos e
/// faz a limpeza dos itens vencidos uma vez por hora.
/// </summary>
public sealed class SyncWorker : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromHours(1);

    private readonly ShareSynchronizer _sync;
    private readonly AdminService _service;
    private readonly SyncStatus _status;
    private readonly ILogger<SyncWorker> _log;

    public SyncWorker(ShareSynchronizer sync, AdminService service, SyncStatus status, ILogger<SyncWorker> log)
    {
        _sync = sync;
        _service = service;
        _status = status;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var report = _service.RunStartupChecks();
            if (report.OrphansRemoved > 0 || report.Problems.Count > 0)
                _log.LogWarning("Verificação de partida: {Orphans} sobra(s) removida(s), {Problems} problema(s).",
                    report.OrphansRemoved, report.Problems.Count);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Falha na verificação de partida.");
        }

        var nextMaintenance = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnce(stoppingToken);
            if (DateTime.UtcNow >= nextMaintenance)
            {
                try { _service.RunMaintenance(); }
                catch (Exception ex) { _log.LogError(ex, "Falha na limpeza automática."); }
                nextMaintenance = DateTime.UtcNow + MaintenanceInterval;
            }
            try { await Task.Delay(ScanInterval, stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }

    public async Task RunOnce(CancellationToken token = default)
    {
        try
        {
            var result = await Task.Run(() => _sync.Reconcile(), token);
            _status.LastResult = result;
            _status.LastError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _status.LastError = ex.Message;
            _log.LogError(ex, "Falha ao conferir a pasta compartilhada.");
        }
        _status.LastRunUtc = DateTime.UtcNow;
    }
}
