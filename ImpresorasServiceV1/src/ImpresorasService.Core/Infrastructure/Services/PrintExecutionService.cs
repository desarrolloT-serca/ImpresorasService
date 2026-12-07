using ImpresorasService.Application.Abstractions;
using ImpresorasService.Domain;
using ImpresorasService.Domain.Entities;
using ImpresorasService.Infrastructure.Options;
using ImpresorasService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ImpresorasService.Infrastructure.Services;

/// <summary>
/// Ejecución de la cola contra el spooler.
///
/// <para><b>Exclusión entre procesos (Fase 2.2).</b> Todas las transiciones de estado de este
/// servicio se aplican con un UPDATE condicionado al estado esperado (<see cref="TryTransitionAsync"/>):
/// leer y escribir son el mismo statement, así que de dos procesos que lleguen a la vez uno afecta a
/// 1 fila y el otro a 0. La que importa de verdad es el paso a <c>Printing</c>: es lo único que
/// impide que dos Workers manden el mismo documento al spooler y salga el papel dos veces.
/// Leer-comprobar-escribir en memoria dejaría abierta la ventana entre la lectura y el guardado.</para>
/// </summary>
public sealed class PrintExecutionService : IPrintExecutionService
{
    private readonly ImpresorasDbContext _db;
    private readonly IPrinterSpooler _spooler;
    private readonly ILogger<PrintExecutionService> _logger;
    private readonly PrintExecutionOptions _options;
    private readonly IRoutingResolver _routingResolver;
    private readonly TimeProvider _timeProvider;
    private readonly IIppConfirmationService? _ipp;

    public PrintExecutionService(
        ImpresorasDbContext db,
        IPrinterSpooler spooler,
        ILogger<PrintExecutionService> logger,
        IOptions<PrintExecutionOptions> options,
        IRoutingResolver routingResolver,
        TimeProvider timeProvider,
        // ponytail: opcional para no tocar las pruebas que no imprimen por IP; en la app siempre está.
        IIppConfirmationService? ipp = null)
    {
        _db = db;
        _spooler = spooler;
        _logger = logger;
        _options = options.Value;
        _routingResolver = routingResolver;
        _timeProvider = timeProvider;
        _ipp = ipp;
    }

    public async Task<int> ExecuteBatchAsync(int batchSize, CancellationToken cancellationToken = default) =>
        await ProcesarAsync(await ElegiblesAsync(batchSize, [], cancellationToken), cancellationToken);

    public async Task<List<TrabajoElegible>> ElegiblesAsync(
        int batchSize, IReadOnlyCollection<int> ocupadas, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        // "Printing" con más antigüedad que el timeout + buffer es un envío que quedó sin resolver.
        // Se recoge aquí para cerrarlo como PrintedUnknown (ver TryProcessOneAsync), NO para
        // reenviarlo: no hay forma de saber si el papel salió y un reenvío duplicaría el pedido.
        // El buffer evita tocar jobs cuyo spooler todavía está trabajando.
        var stalePrintingAfter = TimeSpan.FromSeconds(_options.TimeoutSeconds + 10);
        // Pending >2 min = IngestionService falló al enrutar; rescatar aquí para evitar huérfanos indefinidos.
        var stalePendingAfter = TimeSpan.FromMinutes(2);
        // Solo traer trabajos realmente elegibles. Si hacemos Take antes de comprobar NextRetryAtUtc,
        // muchos RetryScheduled todavia no vencidos pueden ocupar la ventana y dejar fuera reintentos listos.
        var eligible = await _db.PrintJobs
            .AsNoTracking()
            .Where(j =>
                j.Status == PrintJobStatus.Routed
                || (j.Status == PrintJobStatus.RetryScheduled && j.NextRetryAtUtc != null && j.NextRetryAtUtc <= now)
                || (j.Status == PrintJobStatus.Printing && j.UpdatedAtUtc <= now - stalePrintingAfter)
                || (j.Status == PrintJobStatus.Pending && j.UpdatedAtUtc <= now - stalePendingAfter))
            // La impresora con un envío en curso, fuera: su carril la vuelve a pedir al terminar. Así
            // tampoco se cierra como «colgado» un Printing que su carril todavía está enviando.
            .Where(j => j.PrinterId == null || !ocupadas.Contains(j.PrinterId.Value))
            .OrderBy(j => j.NextRetryAtUtc ?? j.CreatedAtUtc)
            .ThenBy(j => j.CreatedAtUtc)
            .Take(batchSize)
            .Select(j => new TrabajoElegible(j.JobId, j.PrinterId, j.Status, j.StoreId, j.DocumentType, j.Channel,
                j.TargetPrinterId))
            .ToListAsync(cancellationToken);
        return eligible;
    }

    public async Task<int> ProcesarAsync(IEnumerable<TrabajoElegible> trabajos, CancellationToken cancellationToken = default)
    {
        var processed = 0;
        foreach (var item in trabajos)
        {
            if (cancellationToken.IsCancellationRequested) break;

            // Rescate de Pending huérfanos: la ingesta los insertó pero el routing lanzó excepción.
            if (item.Status == PrintJobStatus.Pending)
            {
                if (await RescuePendingJobAsync(item.JobId, item.StoreId, item.DocumentType, item.Channel,
                        item.TargetPrinterId, cancellationToken))
                    processed++;
                continue;
            }

            int printerIdToUse;
            if (item.PrinterId != null)
            {
                printerIdToUse = item.PrinterId.Value;
            }
            else
            {
                // Auto-curación: si el job está en Routed pero sin PrinterId, intentamos resolverlo.
                var resolved = item.TargetPrinterId ?? await _routingResolver.ResolvePrinterAsync(
                    item.StoreId,
                    item.DocumentType,
                    item.Channel,
                    cancellationToken);

                if (resolved is null)
                {
                    if (await TryTransitionAsync(
                            item.JobId,
                            [item.Status],
                            PrintJobStatus.ErrorFinal,
                            "ROUTE_NOT_FOUND",
                            "No existe regla activa aplicable para este trabajo (PrinterId nulo).",
                            nextRetryAtUtc: null,
                            newAttemptCount: null,
                            cancellationToken))
                        processed++;

                    continue;
                }

                printerIdToUse = resolved.Value;
            }

            var ok = await TryProcessOneAsync(item.JobId, printerIdToUse, cancellationToken);
            if (ok) processed++;
        }

        return processed;
    }

    private async Task<bool> TryProcessOneAsync(Guid jobId, int printerId, CancellationToken ct)
    {
        // AsNoTracking en todo el método: las transiciones van por ExecuteUpdate, que no refresca las
        // entidades cargadas. Una entidad seguida se quedaría con los valores de antes del UPDATE y
        // el siguiente `FirstOrDefaultAsync` devolvería esa copia rancia en vez de leer la fila.
        var job = await _db.PrintJobs.AsNoTracking().FirstOrDefaultAsync(j => j.JobId == jobId, ct);
        if (job == null) return false;

        // Un Printing colgado se cierra como «Sin confirmar» ANTES de mirar la impresora: las guardas de
        // impresora inactiva o sin conexión lo pasarían a reintento o a error y se reenviaría (auditoría
        // 16/11/2026, is-worker-1). No necesita la impresora para nada.
        var stalePrintingAfter = TimeSpan.FromSeconds(_options.TimeoutSeconds + 10);
        if (job.Status == PrintJobStatus.Printing)
        {
            // Fresco: el envío al spooler sigue en curso, no tocar.
            if (job.UpdatedAtUtc > _timeProvider.GetUtcNow() - stalePrintingAfter)
                return false;

            // Stale: el proceso murió entre el COMMIT de Printing y el resultado del spooler.
            // La BD y la impresora no comparten transacción, así que aquí es imposible saber si
            // el papel llegó a salir. Reenviarlo automáticamente sacaría un segundo documento
            // cada vez que el envío anterior sí había prosperado.
            // Decisión de negocio: parar antes que duplicar. Se marca la incertidumbre y un
            // operador resuelve desde la cola (reimprimir si no salió, o cancelar).
            var closed = await TryTransitionAsync(
                jobId, [PrintJobStatus.Printing], PrintJobStatus.PrintedUnknown,
                "PRINTING_INTERRUPTED",
                "El envío a la impresora se interrumpió sin conocerse el resultado. Puede haberse impreso: compruébelo antes de reimprimir.",
                nextRetryAtUtc: null, newAttemptCount: null, ct);

            if (closed)
                _logger.LogWarning(
                    "JobId={JobId}: Printing sin resolver tras {Seconds}s. Marcado PrintedUnknown; requiere decisión manual (no se reenvía para no duplicar).",
                    jobId, stalePrintingAfter.TotalSeconds);

            return closed;
        }

        // La impresora es la del trabajo releído, no la de la foto del lote: si se desvió a la reserva
        // mientras el lote enviaba otros, va a la reserva (auditoría 16/11/2026, is-worker-2). Sin
        // impresora en la fila (auto-curación), la que resolvió el lote. Cada transición de aquí al
        // reclamo exige además que siga en esa impresora: un desvío entre medias la deja sin efecto y
        // el trabajo sale en el ciclo siguiente, ya a la reserva.
        printerId = job.PrinterId ?? printerId;
        var soloSiImpresora = job.PrinterId;

        var printer = await _db.Printers.AsNoTracking().FirstOrDefaultAsync(p => p.PrinterId == printerId, ct);
        if (printer == null || !printer.IsActive)
        {
            return await TryTransitionAsync(
                jobId, [job.Status], PrintJobStatus.ErrorFinal,
                "PRINTER_INVALID", "Impresora inactiva o inexistente",
                nextRetryAtUtc: null, newAttemptCount: null, ct,
                soloSiImpresora: soloSiImpresora);
        }

        // Guard-rail: si el monitor de conectividad marca KO reciente, evitamos
        // enviar al spooler porque puede devolver "aceptado" aunque el dispositivo
        // fisico esté apagado/no alcanzable.
        // Sin IP ni cola UNC el monitor no tiene a quién sondear (HOST_NOT_CONFIGURED): eso no es
        // «no alcanzable», y una impresora con solo cola local no imprimiría nunca.
        if (printer.LastConnectionOk == false && printer.LastConnectionCheckAtUtc.HasValue
            && !Domain.Connectivity.PrinterConnectivityState.IsHostNotConfiguredError(printer.LastConnectionError))
        {
            var lastCheckAge = _timeProvider.GetUtcNow() - printer.LastConnectionCheckAtUtc.Value;
            if (lastCheckAge <= TimeSpan.FromSeconds(90))
                // Sin conexión: la impresora se pausa (cortacircuitos), sin gastar intentos.
                return await PausarAsync(job, job.Status, printerId,
                    printer.LastConnectionError ?? "sin conexión (monitor de conectividad)", soloSiImpresora, ct);
        }

        if (job.Status != PrintJobStatus.Routed && job.Status != PrintJobStatus.RetryScheduled)
            return false;

        if (job.Status == PrintJobStatus.RetryScheduled && job.NextRetryAtUtc > _timeProvider.GetUtcNow())
            return false;

        // Uno nuevo para una impresora en pausa espera con los demás: la sonda es uno por pausa.
        var pausadaHasta = await _db.PrintJobs.AsNoTracking()
            .Where(j => j.PrinterId == printerId && j.Status == PrintJobStatus.RetryScheduled && j.LastErrorCode == Pausada)
            .OrderByDescending(j => j.NextRetryAtUtc)
            .Select(j => j.NextRetryAtUtc)
            .FirstOrDefaultAsync(ct);
        if (pausadaHasta > _timeProvider.GetUtcNow())
            return await PausarAsync(job, job.Status, printerId, "sigue sin responder", soloSiImpresora, ct, hasta: pausadaHasta);

        if (job.AttemptCount >= _options.MaxAttempts)
        {
            return await TryTransitionAsync(
                jobId, [job.Status], PrintJobStatus.ErrorFinal,
                "RETRIES_EXHAUSTED", "Intentos agotados",
                nextRetryAtUtc: null, newAttemptCount: null, ct,
                soloSiImpresora: soloSiImpresora);
        }

        // CLAIM ATÓMICO. El estado en el WHERE es la exclusión: si otro proceso llegó primero, este
        // ve 0 filas afectadas y no envía nada. AttemptCount se fija a un valor absoluto y no a
        // "+1" a propósito: si alguien lo hubiera incrementado entre la lectura y ahora, también
        // habría cambiado el estado y el WHERE ya no casaría.
        var claimed = await TryTransitionAsync(
            jobId,
            [PrintJobStatus.Routed, PrintJobStatus.RetryScheduled],
            PrintJobStatus.Printing,
            errorCode: null, errorMessage: null,
            nextRetryAtUtc: null,
            newAttemptCount: job.AttemptCount + 1,
            ct,
            soloSiImpresora: soloSiImpresora);

        if (!claimed)
        {
            _logger.LogDebug("JobId={JobId}: otro proceso lo reclamó primero; este ciclo no lo envía.", jobId);
            return false;
        }

        // Desde aquí, sin el token de parada (auditoría M1): cortar el envío puede sacar papel a medias
        // y perder el resultado deja «Sin confirmar» lo que se sabía. Parar el servicio espera a este
        // trabajo (el lote no empieza otro) hasta HostOptions.ShutdownTimeout, que cubre un envío. Si se
        // encadenan PDF, imagen y cola, o Windows se apaga, puede cortarse: queda PRINTING_INTERRUPTED, sin duplicar.
        ct = CancellationToken.None;

        PrintSpoolResult result;
        try
        {
            if (job.PdfBlob is null || job.PdfBlob.Length == 0)
                result = new PrintSpoolResult(false, "PDF_MISSING", "PDF no disponible en la base de datos.", false);
            else
                result = await EnviarAsync(job, job.PdfBlob, printer, ct);
        }
        catch (OperationCanceledException)
        {
            // NO transitorio: ver la nota de WindowsPrintSpooler. El envío estaba en curso cuando
            // venció el plazo, así que no sabemos si salió el papel.
            result = new PrintSpoolResult(false, "NET_TIMEOUT", "Timeout de impresión", false);
        }
        catch (Exception ex)
        {
            // Nota de decisión: no volcamos ex.Message completo al estado final para evitar
            // que información interna se propague a UI/logs. Guardamos un mensaje genérico.
            _logger.LogError(ex, "Excepcion enviando a spooler. JobId={JobId} Printer={PrinterId}", jobId, printerId);
            result = new PrintSpoolResult(false, "SPOOLER_EXCEPTION", "Error en spooler", true);
        }

        // Todas las salidas exigen seguir en Printing: si un operador canceló mientras el spooler
        // trabajaba, su decisión manda y aquí no se pisa.
        if (result.Success)
        {
            var aceptado = await TryTransitionAsync(
                jobId, [PrintJobStatus.Printing], PrintJobStatus.SpoolAccepted,
                errorCode: null, errorMessage: null,
                nextRetryAtUtc: null, newAttemptCount: null, ct,
                eventMessage: result.Detalle ?? "Spooler aceptó el trabajo");

            // Aparte de la transición: si fallara, el watchdog confirma por el estado de la impresora.
            // Por la cola queda null, para que no se confirme con el número de un envío anterior.
            if (aceptado)
                await _db.PrintJobs.Where(j => j.JobId == jobId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.IppJobId, result.IppJobId), ct);

            return true;
        }

        // No responde y no salió nada del servidor: se pausa la impresora y este trabajo recupera el
        // intento (la culpa no es suya).
        if (result is { ErrorCode: "IPP_NO_RESPONSE", SinEnviar: true })
            return await PausarAsync(job, PrintJobStatus.Printing, printerId, result.ErrorMessage ?? "no responde por IP", null, ct);

        if (result.ErrorCode is "NET_TIMEOUT" or "IPP_ERROR_WHILE_PRINTING")
        {
            // Cortado a medias: este queda «Sin confirmar» (abajo) y los demás de la impresora esperan.
            if (result.ErrorCode == "NET_TIMEOUT")
                await PausarRestoAsync(printerId, jobId, "el envío anterior se quedó sin respuesta", ct);

            // El envío se cortó a medias, o la impresora falló con el trabajo a medias: pudo salir
            // papel. Ni error (afirmaría que no se imprimió) ni reintento (duplicaría). Mismo
            // tratamiento que el Printing stale: se marca la incertidumbre y decide un operador.
            await TryTransitionAsync(
                jobId, [PrintJobStatus.Printing], PrintJobStatus.PrintedUnknown,
                result.ErrorCode,
                result.ErrorCode == "NET_TIMEOUT"
                    ? "El envío a la impresora se agotó de tiempo sin conocerse el resultado. Puede haberse impreso: compruébelo antes de reimprimir."
                    : result.ErrorMessage,
                nextRetryAtUtc: null, newAttemptCount: null, ct);

            _logger.LogWarning(
                "JobId={JobId}: {Code}. Marcado PrintedUnknown; requiere decisión manual (no se reenvía para no duplicar).",
                jobId, result.ErrorCode);

            return true;
        }

        var attemptCount = job.AttemptCount + 1;
        if (result.IsTransient && attemptCount < _options.MaxAttempts)
        {
            var delaySec = _options.BackoffSeconds[Math.Min(attemptCount - 1, _options.BackoffSeconds.Length - 1)];
            await TryTransitionAsync(
                jobId, [PrintJobStatus.Printing], PrintJobStatus.RetryScheduled,
                result.ErrorCode, result.ErrorMessage,
                nextRetryAtUtc: _timeProvider.GetUtcNow().AddSeconds(delaySec),
                newAttemptCount: null, ct);

            return true;
        }

        var errCode = result.ErrorCode ?? "UNKNOWN";
        var errMsg = result.ErrorMessage ?? "Error desconocido";
        _logger.LogWarning("Impresion fallida JobId={JobId} Printer={Printer} Code={Code} Msg={Msg}",
            jobId, printer.PrinterName, errCode, errMsg);

        await TryTransitionAsync(
            jobId, [PrintJobStatus.Printing], PrintJobStatus.ErrorFinal,
            errCode, errMsg, nextRetryAtUtc: null, newAttemptCount: null, ct);

        return true;
    }

    // Primero por IP (IPP: sin cola, driver ni Sumatra); si no sale nada por IP (no responde, no
    // acepta el formato, rechaza el trabajo), por su cola de Windows (decisión del usuario,
    // 26/10/2026). Sin cola, el motivo de IPP. Si el envío por IP se corta a medias no se prueba la
    // cola: podría salir dos veces.
    private async Task<PrintSpoolResult> EnviarAsync(PrintJob job, byte[] pdf, Printer printer, CancellationToken ct)
    {
        // Simulación (UseRealSpooler=false): tampoco por IP, que también es papel real.
        if (_spooler is NoOpPrintSpooler)
            return await _spooler.SendToPrinterAsync(pdf, printer.SpoolQueue ?? "", ct);

        PrintSpoolResult? porIp = null;
        if (_ipp is not null && !string.IsNullOrWhiteSpace(printer.Host))
        {
            // Si la impresora ya abortó este documento al leerlo, esta vez como imagen (decisión D2).
            var comoImagen = await _db.PrintJobEvents.AnyAsync(
                e => e.JobId == job.JobId && e.ErrorCode == "IPP_DOCUMENT_ERROR", ct);
            porIp = await _ipp.PrintPdfAsync(printer.Host, pdf, IIppConfirmationService.JobNameFor(job.DocumentType, job.ExternalJobId, job.NumDocumento), comoImagen, ct);
            if (porIp is { SinEnviar: false })
                return porIp;
        }

        // Solo por IP (SoloIp): aunque la ficha tenga cola, queda el motivo de IPP.
        if (!string.IsNullOrWhiteSpace(printer.SpoolQueue) && _spooler is not SinColaPrintSpooler)
            return await _spooler.SendToPrinterAsync(pdf, printer.SpoolQueue, ct);
        return porIp ?? new PrintSpoolResult(false, "NO_PRINT_ROUTE",
            "La impresora no tiene IP válida ni cola de Windows.", false);
    }

    // --- Cortacircuitos por impresora (ERP_SERCA docs/impresion/c_88 §7) ---
    // Una impresora que no responde se pausa: sus trabajos pasan a reintento sin gastar intentos y,
    // vencida la pausa, uno hace de sonda. Un trabajo que lleva MaxEsperaImpresoraMinutes esperando
    // queda en Error (PRINTER_UNREACHABLE), que se puede desviar a la reserva (docs/75).
    // ponytail: la pausa es fija; con apagones largos, sondas cada PausaImpresoraSeconds (una por pausa).
    internal const string Pausada = "PRINTER_PAUSED";

    private string MensajePausa(string motivo) =>
        $"Impresora en pausa: {motivo.TrimEnd('.', ' ')}. Se vuelve a probar en {_options.PausaImpresoraSeconds} s; no gasta intentos.";

    private async Task<bool> PausarAsync(PrintJob job, PrintJobStatus esperado, int printerId, string motivo,
        int? soloSiImpresora, CancellationToken ct, DateTimeOffset? hasta = null)
    {
        var ahora = _timeProvider.GetUtcNow();
        if (ahora - job.CreatedAtUtc >= TimeSpan.FromMinutes(_options.MaxEsperaImpresoraMinutes))
            return await TryTransitionAsync(
                job.JobId, [esperado], PrintJobStatus.ErrorFinal, "PRINTER_UNREACHABLE",
                $"La impresora no ha respondido en {_options.MaxEsperaImpresoraMinutes} min ({motivo.TrimEnd('.', ' ')}).",
                nextRetryAtUtc: null, newAttemptCount: job.AttemptCount, ct, soloSiImpresora: soloSiImpresora);

        var fin = hasta ?? ahora.AddSeconds(_options.PausaImpresoraSeconds);
        var pausado = await TryTransitionAsync(
            job.JobId, [esperado], PrintJobStatus.RetryScheduled, Pausada, MensajePausa(motivo),
            nextRetryAtUtc: fin, newAttemptCount: job.AttemptCount, ct, soloSiImpresora: soloSiImpresora);
        if (hasta is null)
        {
            _logger.LogWarning("Impresora {PrinterId} en pausa {Seconds} s: {Motivo}", printerId, _options.PausaImpresoraSeconds, motivo);
            await PausarRestoAsync(printerId, job.JobId, motivo, ct, fin);
        }
        return pausado;
    }

    // Los demás trabajos de la impresora que esperan salir, a la misma pausa, cada uno con su evento.
    private async Task PausarRestoAsync(int printerId, Guid salvo, string motivo, CancellationToken ct, DateTimeOffset? fin = null)
    {
        var ahora = _timeProvider.GetUtcNow();
        var hasta = fin ?? ahora.AddSeconds(_options.PausaImpresoraSeconds);
        var mensaje = MensajePausa(motivo);
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var esperando = _db.PrintJobs.Where(j => j.PrinterId == printerId && j.JobId != salvo
            && (j.Status == PrintJobStatus.Routed
                || (j.Status == PrintJobStatus.RetryScheduled && (j.NextRetryAtUtc == null || j.NextRetryAtUtc < hasta))));
        var antes = await esperando.AsNoTracking().Select(j => new { j.JobId, j.Status }).ToListAsync(ct);
        if (antes.Count == 0)
            return;
        await esperando.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, PrintJobStatus.RetryScheduled)
            .SetProperty(x => x.LastErrorCode, Pausada)
            .SetProperty(x => x.LastErrorMessage, mensaje)
            .SetProperty(x => x.NextRetryAtUtc, hasta)
            .SetProperty(x => x.UpdatedAtUtc, ahora), ct);
        await _db.PrintJobEvents.AddRangeAsync(antes.Select(a => new PrintJobEvent
        {
            JobId = a.JobId,
            EventType = "StatusChanged",
            OldStatus = a.Status,
            NewStatus = PrintJobStatus.RetryScheduled,
            ErrorCode = Pausada,
            Message = mensaje,
            ActorType = "system",
            OccurredAtUtc = ahora
        }), ct);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<bool> RescuePendingJobAsync(
        Guid jobId, int storeId, string documentType, string channel, int? targetPrinterId, CancellationToken ct)
    {
        var resolved = targetPrinterId ?? await _routingResolver.ResolvePrinterAsync(storeId, documentType, channel, ct);

        if (resolved is null)
        {
            return await TryTransitionAsync(
                jobId, [PrintJobStatus.Pending], PrintJobStatus.ErrorFinal,
                "ROUTE_NOT_FOUND", "No existe regla activa aplicable para este trabajo.",
                nextRetryAtUtc: null, newAttemptCount: null, ct);
        }

        var routed = await TryTransitionAsync(
            jobId, [PrintJobStatus.Pending], PrintJobStatus.Routed,
            errorCode: null, errorMessage: null,
            nextRetryAtUtc: null, newAttemptCount: null, ct,
            eventMessage: $"Re-enrutado (rescate de Pending huérfano) a impresora {resolved}.",
            eventType: "ROUTED",
            printerId: resolved);

        if (routed)
            _logger.LogInformation("Rescate Pending: job {JobId} enrutado a impresora {PrinterId}.", jobId, resolved);

        return routed;
    }

    /// <summary>
    /// Aplica una transición solo si el trabajo sigue en uno de los estados esperados, y registra el
    /// evento correspondiente. Devuelve <c>true</c> si la fila se modificó.
    ///
    /// <para>El estado en el WHERE es lo que da la exclusión mutua entre procesos: la lectura y la
    /// escritura ocurren en el mismo statement, así que no hay ventana en la que otro Worker pueda
    /// colarse.</para>
    /// </summary>
    private async Task<bool> TryTransitionAsync(
        Guid jobId,
        PrintJobStatus[] expectedStatuses,
        PrintJobStatus newStatus,
        string? errorCode,
        string? errorMessage,
        DateTimeOffset? nextRetryAtUtc,
        int? newAttemptCount,
        CancellationToken ct,
        string? eventMessage = null,
        string eventType = "StatusChanged",
        int? printerId = null,
        int? soloSiImpresora = null)
    {
        var now = _timeProvider.GetUtcNow();

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // El estado anterior se lee dentro de la transacción solo para el evento; quién puede
        // escribir lo decide el WHERE del UPDATE, no esta lectura.
        var oldStatus = await _db.PrintJobs
            .AsNoTracking()
            .Where(j => j.JobId == jobId)
            .Select(j => (PrintJobStatus?)j.Status)
            .FirstOrDefaultAsync(ct);

        var rows = await ApplyUpdateAsync();
        if (rows != 1)
        {
            await tx.CommitAsync(ct);
            return false;
        }

        await _db.PrintJobEvents.AddAsync(new PrintJobEvent
        {
            JobId = jobId,
            EventType = eventType,
            OldStatus = oldStatus,
            NewStatus = newStatus,
            ErrorCode = errorCode,
            Message = eventMessage ?? errorMessage,
            ActorType = "system",
            OccurredAtUtc = now
        }, ct);

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;

        // Dos variantes en vez de un setter condicional: EF traduce cada SetProperty a SQL, y meter
        // ahí un ?? sobre un valor capturado es pedirle una traducción que no necesita existir.
        Task<int> ApplyUpdateAsync()
        {
            // Comparaciones escalares y no expectedStatuses.Contains(...): Status se persiste como
            // texto (HasConversion<string>), y el IN generado a partir de la lista no aplicaba el
            // conversor — el UPDATE no casaba con ninguna fila y toda transición se perdía en
            // silencio. Ningún caso necesita más de dos estados esperados.
            var expected1 = expectedStatuses[0];
            var expected2 = expectedStatuses.Length > 1 ? expectedStatuses[1] : expected1;

            var query = _db.PrintJobs
                .Where(j => j.JobId == jobId && (j.Status == expected1 || j.Status == expected2));
            // Además del estado, la impresora: un desvío no cambia el estado (sigue Routed) y sin esto el
            // reclamo casaría y el PDF saldría por la impresora de antes.
            if (soloSiImpresora is int impresora)
                query = query.Where(j => j.PrinterId == impresora);

            if (newAttemptCount.HasValue && printerId.HasValue)
                return query.ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, newStatus)
                    .SetProperty(x => x.LastErrorCode, errorCode)
                    .SetProperty(x => x.LastErrorMessage, errorMessage)
                    .SetProperty(x => x.NextRetryAtUtc, nextRetryAtUtc)
                    .SetProperty(x => x.AttemptCount, newAttemptCount.Value)
                    .SetProperty(x => x.PrinterId, printerId)
                    .SetProperty(x => x.UpdatedAtUtc, now), ct);

            if (newAttemptCount.HasValue)
                return query.ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, newStatus)
                    .SetProperty(x => x.LastErrorCode, errorCode)
                    .SetProperty(x => x.LastErrorMessage, errorMessage)
                    .SetProperty(x => x.NextRetryAtUtc, nextRetryAtUtc)
                    .SetProperty(x => x.AttemptCount, newAttemptCount.Value)
                    .SetProperty(x => x.UpdatedAtUtc, now), ct);

            if (printerId.HasValue)
                return query.ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, newStatus)
                    .SetProperty(x => x.LastErrorCode, errorCode)
                    .SetProperty(x => x.LastErrorMessage, errorMessage)
                    .SetProperty(x => x.NextRetryAtUtc, nextRetryAtUtc)
                    .SetProperty(x => x.PrinterId, printerId)
                    .SetProperty(x => x.UpdatedAtUtc, now), ct);

            return query.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, newStatus)
                .SetProperty(x => x.LastErrorCode, errorCode)
                .SetProperty(x => x.LastErrorMessage, errorMessage)
                .SetProperty(x => x.NextRetryAtUtc, nextRetryAtUtc)
                .SetProperty(x => x.UpdatedAtUtc, now), ct);
        }
    }
}
