using ImpresorasService.Application.Abstractions;
using ImpresorasService.Application.Services;
using ImpresorasService.Domain;
using ImpresorasService.Domain.Entities;
using ImpresorasService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ImpresorasService.Infrastructure.Repositories;

public class PrintJobRepository : IPrintJobRepository
{
    private readonly ImpresorasDbContext _dbContext;

    public PrintJobRepository(ImpresorasDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<bool> ExistsBySourceExternalIdAsync(
        string sourceSystem,
        string externalJobId,
        CancellationToken cancellationToken)
    {
        return await _dbContext.PrintJobs
            .Where(x => x.SourceSystem == sourceSystem && x.ExternalJobId == externalJobId)
            .AnyAsync(cancellationToken);
    }

    public async Task AddAsync(PrintJob printJob, CancellationToken cancellationToken)
    {
        await _dbContext.PrintJobs.AddAsync(printJob, cancellationToken);
    }

    public async Task AddEventAsync(PrintJobEvent printJobEvent, CancellationToken cancellationToken)
    {
        await _dbContext.PrintJobEvents.AddAsync(printJobEvent, cancellationToken);
    }

    public async Task<Guid?> CompleteWaitingPdfAsync(
        string sourceSystem,
        string externalJobId,
        PrintJob cambios,
        PrintJobEvent evento,
        CancellationToken cancellationToken)
    {
        var ids = await _dbContext.PrintJobs.AsNoTracking()
            .Where(x => x.SourceSystem == sourceSystem && x.ExternalJobId == externalJobId
                && x.Status == PrintJobStatus.RetryScheduled
                && x.LastErrorCode == IngestionService.PdfDownloadRetryCode)
            .Select(x => x.JobId)
            .Take(1)
            .ToListAsync(cancellationToken);
        if (ids.Count == 0)
            return null;
        var jobId = ids[0];

        // UPDATE condicionado y su evento, juntos o ninguno (como ResetForResendAsync).
        await using var tx = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        var updated = await _dbContext.PrintJobs
            .Where(x => x.JobId == jobId
                && x.Status == PrintJobStatus.RetryScheduled
                && x.LastErrorCode == IngestionService.PdfDownloadRetryCode)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, cambios.Status)
                .SetProperty(x => x.PdfBlob, cambios.PdfBlob)
                .SetProperty(x => x.PdfSha256, cambios.PdfSha256)
                .SetProperty(x => x.LastErrorCode, cambios.LastErrorCode)
                .SetProperty(x => x.LastErrorMessage, cambios.LastErrorMessage)
                .SetProperty(x => x.UpdatedAtUtc, cambios.UpdatedAtUtc), cancellationToken);
        if (updated != 1)
            return null;

        evento.JobId = jobId;
        _dbContext.PrintJobEvents.Add(evento);
        await _dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return jobId;
    }

    public async Task MarkSourcePrintJobsProcessedAsync(
        IReadOnlyList<long> sourceJobIds,
        CancellationToken cancellationToken)
    {
        if (sourceJobIds is null || sourceJobIds.Count == 0)
            return;

        // Nota de decisión: cargamos y marcamos en memoria en vez de ExecuteUpdate para mantener
        // la operación dentro del mismo SaveChangesAsync del caller (atomicidad con PrintJobs).
        var rows = await _dbContext.SourcePrintJobs
            .Where(x => sourceJobIds.Contains(x.Id))
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
            row.IsProcessed = true;
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken)
    {
        return _dbContext.SaveChangesAsync(cancellationToken);
    }

    public void ClearTracking()
    {
        _dbContext.ChangeTracker.Clear();
    }
}
