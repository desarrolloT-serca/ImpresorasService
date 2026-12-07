using ImpresorasService.Domain;

namespace ImpresorasService.Application.Abstractions;

/// <summary>Un trabajo listo para procesar, tal como lo eligió el lote.</summary>
public sealed record TrabajoElegible(
    Guid JobId, int? PrinterId, PrintJobStatus Status, int StoreId, string DocumentType, string Channel,
    int? TargetPrinterId = null);

/// <summary>
/// Servicio que procesa jobs en estado Routed/RetryScheduled y los envía al spooler.
/// </summary>
public interface IPrintExecutionService
{
    /// <summary>
    /// Ejecuta un lote de jobs elegibles. Retorna el número procesado.
    /// </summary>
    Task<int> ExecuteBatchAsync(int batchSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los trabajos elegibles, sin los de las impresoras <paramref name="ocupadas"/> (las que tienen un
    /// envío en curso en otro carril del Worker; ERP_SERCA docs/impresion/c_88 §7).
    /// </summary>
    Task<List<TrabajoElegible>> ElegiblesAsync(int batchSize, IReadOnlyCollection<int> ocupadas, CancellationToken cancellationToken = default);

    /// <summary>Procesa los trabajos en orden, uno tras otro. Retorna el número procesado.</summary>
    Task<int> ProcesarAsync(IEnumerable<TrabajoElegible> trabajos, CancellationToken cancellationToken = default);
}
