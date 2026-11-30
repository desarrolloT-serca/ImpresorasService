using System.Collections.Concurrent;
using ImpresorasService.Domain;
using ImpresorasService.Infrastructure.Persistence;
using ImpresorasService.Application.Abstractions;
using ImpresorasService.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace ImpresorasService.Worker;

public sealed class PrintExecutionBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IOptions<PrintExecutionOptions> _options;
    private readonly ILogger<PrintExecutionBackgroundService> _logger;
    private readonly WorkerLockState _lockState;

    public PrintExecutionBackgroundService(
        IServiceProvider serviceProvider,
        IOptions<PrintExecutionOptions> options,
        ILogger<PrintExecutionBackgroundService> logger,
        WorkerLockState lockState)
    {
        _serviceProvider = serviceProvider;
        _options = options;
        _logger = logger;
        _lockState = lockState;
    }

    // Un carril por impresora (ERP_SERCA docs/impresion/c_88 §7): cada vuelta reparte los trabajos
    // elegibles entre las impresoras libres y no espera a que terminen. Una impresora lenta o colgada
    // solo retiene su carril; las demás siguen saliendo. Cada carril con su ámbito (y su DbContext).
    private readonly ConcurrentDictionary<int, byte> _ocupadas = new();
    private readonly List<Task> _carriles = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Print Execution worker iniciado. Polling cada {Seconds}s, hasta {Max} impresoras a la vez",
            _options.Value.PollIntervalSeconds, _options.Value.MaxImpresorasALaVez);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // G4.1: sin el lock de instancia única, esta réplica no envía al spooler (evita impresiones duplicadas).
                if (!_lockState.IsHolder)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                var hayTrabajo = false;
                try
                {
                    hayTrabajo = await RepartirAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (FallosBd.EsFalloDeConexion(ex))
                {
                    // La base no responde: lo anota EstadoBd, una vez y con el motivo.
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error inesperado en ciclo de impresión.");
                }

                // Con trabajo, la vuelta siguiente enseguida: los carriles que terminan piden más.
                await Task.Delay(hayTrabajo ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(_options.Value.PollIntervalSeconds), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            // Los envíos en curso terminan solos (no se cortan a medias; ver PrintExecutionService).
            await Task.WhenAll(_carriles);
        }
    }

    private async Task<bool> RepartirAsync(CancellationToken ct)
    {
        _carriles.RemoveAll(t => t.IsCompleted);
        var opciones = _options.Value;
        List<TrabajoElegible> lote;
        using (var scope = _serviceProvider.CreateScope())
            lote = await scope.ServiceProvider.GetRequiredService<IPrintExecutionService>()
                .ElegiblesAsync(opciones.BatchSize, _ocupadas.Keys.ToArray(), ct);
        if (lote.Count == 0)
            return false;

        // Sin impresora todavía (pendientes huérfanos o Routed sin PrinterId): aquí, como antes.
        var sinCarril = lote.Where(t => t.PrinterId is null || t.Status == PrintJobStatus.Pending).ToList();
        foreach (var grupo in lote.Except(sinCarril).GroupBy(t => t.PrinterId!.Value))
        {
            if (_ocupadas.Count >= Math.Max(1, opciones.MaxImpresorasALaVez))
                break;
            if (!_ocupadas.TryAdd(grupo.Key, 0))
                continue;
            var trabajos = grupo.ToList();
            _carriles.Add(Task.Run(() => CarrilAsync(grupo.Key, trabajos, ct), CancellationToken.None));
        }

        if (sinCarril.Count > 0)
        {
            using var scope = _serviceProvider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IPrintExecutionService>().ProcesarAsync(sinCarril, ct);
        }
        return true;
    }

    private async Task CarrilAsync(int impresora, List<TrabajoElegible> trabajos, CancellationToken ct)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var procesados = await scope.ServiceProvider.GetRequiredService<IPrintExecutionService>().ProcesarAsync(trabajos, ct);
            if (procesados > 0)
                _logger.LogInformation("Impresora {PrinterId}: {Processed} trabajos procesados.", impresora, procesados);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (FallosBd.EsFalloDeConexion(ex)) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error inesperado en el carril de la impresora {PrinterId}.", impresora);
        }
        finally
        {
            _ocupadas.TryRemove(impresora, out _);
        }
    }
}
