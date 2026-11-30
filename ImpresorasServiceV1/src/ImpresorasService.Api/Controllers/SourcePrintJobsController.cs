using ImpresorasService.Domain;
using ImpresorasService.Domain.Entities;
using ImpresorasService.Infrastructure;
using ImpresorasService.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ImpresorasService.Api.Controllers;

[ApiController]
[Authorize(Policy = "AdminOnly")]
[Route("api/[controller]")]
public class SourcePrintJobsController : ControllerBase
{
    private readonly ImpresorasDbContext _dbContext;

    public SourcePrintJobsController(ImpresorasDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    // Cancela todos los PrintJobs de prueba que aún no hayan llegado al spooler.
    // Los que ya están en SpoolAccepted ya fueron enviados a Windows; no los toca.
    [HttpPost("test/cancel-all")]
    public async Task<IActionResult> CancelAllTestJobs(
        [FromQuery] string? runId,
        CancellationToken cancellationToken)
    {
        var activeStates = new[]
        {
            PrintJobStatus.Pending, PrintJobStatus.Routed,
            PrintJobStatus.RetryScheduled, PrintJobStatus.Printing,
            PrintJobStatus.PrinterBlocked
        };

        var query = _dbContext.PrintJobs
            .Where(j => j.SourceSystem == "PRUEBA" && activeStates.Contains(j.Status));

        if (!string.IsNullOrWhiteSpace(runId))
            query = query.Where(j => EF.Functions.Like(j.ExternalJobId, $"%{runId}%"));

        var jobs = await query.ToListAsync(cancellationToken);

        if (jobs.Count == 0)
            return Ok(new { cancelled = 0 });

        var now = DateTimeOffset.UtcNow;
        var events = new List<PrintJobEvent>();
        foreach (var job in jobs)
        {
            var old = job.Status;
            job.Status = PrintJobStatus.Cancelled;
            job.NextRetryAtUtc = null;
            job.UpdatedAtUtc = now;
            events.Add(new PrintJobEvent
            {
                JobId = job.JobId,
                EventType = "CANCELLED_BY_USER",
                OldStatus = old,
                NewStatus = PrintJobStatus.Cancelled,
                ActorType = "system",
                Message = "Cancelación masiva de trabajos de prueba desde UI.",
                OccurredAtUtc = now
            });
        }

        _dbContext.PrintJobEvents.AddRange(events);
        await _dbContext.SaveChangesAsync(cancellationToken);
        return Ok(new { cancelled = jobs.Count });
    }

    [HttpPost("test")]
    public async Task<IActionResult> CreateTestJob(
        [FromBody] CreateSourcePrintJobRequest request,
        CancellationToken cancellationToken)
    {
        string sourceSystem = Catalogos.Normalizar(request.SourceSystem) ?? Catalogos.OrigenPruebas;
        string externalJobId = string.IsNullOrWhiteSpace(request.ExternalJobId)
            ? $"JOB-{Guid.NewGuid():N}"
            : request.ExternalJobId;
        // Valores de los catálogos (ERP_SERCA docs/impresion/c_88, D-88.17): sin esto la base lo rechaza con un
        // 500. Se aceptan los transitorios (canal DEFAULT) mientras la pantalla de Pruebas anterior los mande.
        var documentType = Catalogos.Normalizar(request.DocumentType);
        var channel = Catalogos.Normalizar(request.Channel) ?? Catalogos.CanalPorDefecto;
        if (documentType is null || !await _dbContext.DocumentTypes.AnyAsync(t => t.Code == documentType, cancellationToken))
            return BadRequest(new { message = "Tipo de documento obligatorio y de la lista (A, P, C, T o AB)." });
        if (!await _dbContext.Channels.AnyAsync(c => c.Code == channel, cancellationToken))
            return BadRequest(new { message = $"Canal desconocido: {channel}." });
        if (!await _dbContext.SourceSystems.AnyAsync(s => s.Code == sourceSystem, cancellationToken))
            return BadRequest(new { message = $"Origen desconocido: {sourceSystem}." });

        bool existsInSource = await _dbContext.SourcePrintJobs
            .AsNoTracking()
            .Where(x => x.SourceSystem == sourceSystem && x.ExternalJobId == externalJobId)
            .AnyAsync(cancellationToken);

        bool existsInQueue = await _dbContext.PrintJobs
            .AsNoTracking()
            .Where(x => x.SourceSystem == sourceSystem && x.ExternalJobId == externalJobId)
            .AnyAsync(cancellationToken);

        if (existsInSource || existsInQueue)
        {
            return Conflict(new
            {
                message = "Trabajo duplicado: SourceSystem + ExternalJobId ya existe.",
                sourceSystem,
                externalJobId
            });
        }

        var row = new SourcePrintJobRecord
        {
            SourceSystem = sourceSystem,
            ExternalJobId = externalJobId,
            StoreId = request.StoreId,
            DocumentType = documentType,
            Channel = channel,
            PdfBlob = request.PdfBlob?.Length > 0 ? request.PdfBlob
                : string.IsNullOrWhiteSpace(request.PdfUrl) ? MinimalPdf.Bytes : null,
            PdfUrl = string.IsNullOrWhiteSpace(request.PdfUrl) ? null : request.PdfUrl.Trim(),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            IsProcessed = false
        };

        _dbContext.SourcePrintJobs.Add(row);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            row.Id,
            row.ExternalJobId,
            row.StoreId,
            row.CreatedAtUtc
        });
    }

    [HttpGet]
    public async Task<IActionResult> GetPending(CancellationToken cancellationToken)
    {
        var rows = await _dbContext.SourcePrintJobs
            .AsNoTracking()
            .OrderByDescending(x => x.Id)
            .Take(100)
            .Select(x => new
            {
                x.Id,
                x.SourceSystem,
                x.ExternalJobId,
                x.StoreId,
                x.DocumentType,
                x.Channel,
                x.IsProcessed,
                x.CreatedAtUtc
            })
            .ToListAsync(cancellationToken);

        return Ok(rows);
    }
}

public class CreateSourcePrintJobRequest
{
    public string? SourceSystem { get; set; }
    public string? ExternalJobId { get; set; }
    public int StoreId { get; set; } = 101;
    public string? DocumentType { get; set; }
    public string? Channel { get; set; }
    public byte[]? PdfBlob { get; set; }
    public string? PdfUrl { get; set; }
}
