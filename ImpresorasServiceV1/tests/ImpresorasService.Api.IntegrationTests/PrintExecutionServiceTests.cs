using ImpresorasService.Application.Abstractions;
using ImpresorasService.Domain;
using ImpresorasService.Domain.Entities;
using ImpresorasService.Infrastructure.Options;
using ImpresorasService.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ImpresorasService.Api.IntegrationTests;

public sealed class PrintExecutionServiceTests
{
    [Fact]
    public async Task ExecuteBatchAsync_processes_due_retry_jobs_even_when_future_retries_exist()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var db = setup.Db;
        var now = DateTimeOffset.UtcNow;
        var printerId = 10;
        var dueJobId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

        db.Stores.Add(new Store
        {
            StoreId = 1,
            Name = "Store 1",
            IsActive = true,
        });
        db.Printers.Add(new Printer
        {
            PrinterId = printerId,
            PrinterName = "Printer 1",
            SpoolQueue = "QUEUE",
            StoreId = 1,
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        for (var i = 1; i <= 80; i++)
        {
            db.PrintJobs.Add(MakeRetryJob(
                new Guid($"00000000-0000-0000-0000-{i:000000000000}"),
                printerId,
                now.AddMinutes(i)));
        }

        db.PrintJobs.Add(MakeRetryJob(dueJobId, printerId, now.AddSeconds(-5)));
        await db.SaveChangesAsync();

        var spooler = new FakeSpooler((_, _, _) => Task.FromResult(
            new PrintSpoolResult(false, "OFFLINE", "Impresora desconectada", true)));
        var service = new PrintExecutionService(
            db,
            spooler,
            NullLogger<PrintExecutionService>.Instance,
            Options.Create(new PrintExecutionOptions
            {
                BatchSize = 10,
                MaxAttempts = 4,
                BackoffSeconds = [15, 30, 60, 90],
                TimeoutSeconds = 30
            }),
            new NullRoutingResolver(),
            TimeProvider.System);

        var processed = await service.ExecuteBatchAsync(10);
        // El servicio escribe con ExecuteUpdate, que no refresca las entidades ya seguidas por
        // este contexto. En produccion cada ciclo abre su propio scope; aqui hay que soltarlas
        // a mano o las aserciones leerian la copia en memoria de antes del UPDATE.
        db.ChangeTracker.Clear();

        var dueJob = await db.PrintJobs.SingleAsync(j => j.JobId == dueJobId);
        Assert.Equal(1, processed);
        Assert.Equal(1, spooler.CallCount);
        Assert.Equal(2, dueJob.AttemptCount);
        Assert.Equal(PrintJobStatus.RetryScheduled, dueJob.Status);
        Assert.True(dueJob.NextRetryAtUtc > now);
    }

    // Carriles por impresora (ERP_SERCA c_88 §7): los trabajos de una impresora con un envío en curso
    // no se eligen; los de las demás, sí.
    [Fact]
    public async Task ElegiblesAsync_deja_fuera_las_impresoras_ocupadas()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var db = setup.Db;
        var now = DateTimeOffset.UtcNow;
        db.Stores.Add(new Store { StoreId = 1, Name = "Store 1", IsActive = true });
        foreach (var id in new[] { 10, 11 })
            db.Printers.Add(new Printer { PrinterId = id, PrinterName = $"P{id}", StoreId = 1, IsActive = true, CreatedAtUtc = now, UpdatedAtUtc = now });
        db.PrintJobs.Add(MakeRetryJob(Guid.NewGuid(), 10, now.AddSeconds(-5)));
        db.PrintJobs.Add(MakeRetryJob(Guid.NewGuid(), 11, now.AddSeconds(-5)));
        await db.SaveChangesAsync();
        var service = new PrintExecutionService(db, new FakeSpooler((_, _, _) => Task.FromResult(new PrintSpoolResult(true, null, null, false))),
            NullLogger<PrintExecutionService>.Instance, Options.Create(new PrintExecutionOptions()), new NullRoutingResolver(), TimeProvider.System);

        var libres = await service.ElegiblesAsync(10, [10]);

        Assert.Equal([11], libres.Select(t => t.PrinterId!.Value));
        Assert.Equal(2, (await service.ElegiblesAsync(10, [])).Count);
    }

    // Cortacircuitos (c_88 §7): la impresora que no responde se pausa entera, sin gastar intentos, y
    // las demás siguen; un trabajo que lleva más de MaxEsperaImpresoraMinutes esperando, a Error.
    [Fact]
    public async Task Impresora_que_no_responde_se_pausa_sin_gastar_intentos()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var db = setup.Db;
        var now = DateTimeOffset.UtcNow;
        db.Stores.Add(new Store { StoreId = 1, Name = "Store 1", IsActive = true });
        foreach (var id in new[] { 10, 11 })
            db.Printers.Add(new Printer { PrinterId = id, PrinterName = $"P{id}", SpoolQueue = $"Q{id}", StoreId = 1, IsActive = true, CreatedAtUtc = now, UpdatedAtUtc = now });
        Guid sonda = Guid.NewGuid(), espera = Guid.NewGuid(), otra = Guid.NewGuid(), vieja = Guid.NewGuid();
        db.PrintJobs.Add(MakeRetryJob(sonda, 10, now.AddSeconds(-5)));
        db.PrintJobs.Add(MakeRetryJob(espera, 10, now.AddSeconds(-4)));
        db.PrintJobs.Add(MakeRetryJob(otra, 11, now.AddSeconds(-3)));
        await db.SaveChangesAsync();
        var spooler = new FakeSpooler((_, cola, _) => Task.FromResult(
            new PrintSpoolResult(false, "IPP_NO_RESPONSE", "La impresora no responde por IPP.", true, SinEnviar: true)));
        var service = new PrintExecutionService(db, spooler, NullLogger<PrintExecutionService>.Instance,
            Options.Create(new PrintExecutionOptions { PausaImpresoraSeconds = 60, MaxEsperaImpresoraMinutes = 60 }),
            new NullRoutingResolver(), TimeProvider.System);

        // Solo la sonda de la impresora 10: el que espera no se envía.
        await service.ProcesarAsync((await service.ElegiblesAsync(10, [11])).Take(1));
        db.ChangeTracker.Clear();

        var jobs = await db.PrintJobs.ToDictionaryAsync(j => j.JobId);
        Assert.Equal(1, spooler.CallCount);
        foreach (var id in new[] { sonda, espera })
        {
            Assert.Equal(PrintJobStatus.RetryScheduled, jobs[id].Status);
            Assert.Equal("PRINTER_PAUSED", jobs[id].LastErrorCode);
            Assert.Equal(1, jobs[id].AttemptCount); // el de antes: la pausa no gasta intentos
            Assert.True(jobs[id].NextRetryAtUtc > now.AddSeconds(50));
        }
        Assert.Null(jobs[otra].LastErrorCode); // la otra impresora, intacta
        Assert.True(await db.PrintJobEvents.AnyAsync(e => e.JobId == espera && e.ErrorCode == "PRINTER_PAUSED"));

        // Más de una hora esperando: a Error, que se puede desviar a la reserva.
        var job = MakeRetryJob(vieja, 10, now.AddSeconds(-5));
        job.CreatedAtUtc = now.AddMinutes(-61);
        db.PrintJobs.Add(job);
        await db.PrintJobs.Where(j => j.PrinterId == 10 && j.JobId != vieja)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRetryAtUtc, now.AddSeconds(-1)));
        await db.SaveChangesAsync();
        await service.ProcesarAsync((await service.ElegiblesAsync(10, [11])).Where(t => t.JobId == vieja));
        db.ChangeTracker.Clear();
        var final = await db.PrintJobs.SingleAsync(j => j.JobId == vieja);
        Assert.Equal(PrintJobStatus.ErrorFinal, final.Status);
        Assert.Equal("PRINTER_UNREACHABLE", final.LastErrorCode);
    }

    private static PrintJob MakeRetryJob(Guid jobId, int printerId, DateTimeOffset nextRetryAtUtc)
    {
        return new PrintJob
        {
            JobId = jobId,
            SourceSystem = "TEST",
            ExternalJobId = "JOB-" + jobId.ToString("N"),
            StoreId = 1,
            DocumentType = "ALBARAN",
            Channel = "DEFAULT",
            PdfBlob = [0x25, 0x50, 0x44, 0x46],
            PdfSha256 = "abc123",
            Status = PrintJobStatus.RetryScheduled,
            PrinterId = printerId,
            AttemptCount = 1,
            NextRetryAtUtc = nextRetryAtUtc,
            CorrelationId = Guid.NewGuid(),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private sealed class NullRoutingResolver : IRoutingResolver
    {
        public Task<int?> ResolvePrinterAsync(
            int storeId,
            string documentType,
            string channel,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<int?>(null);
        }

        public Task<IReadOnlyList<int?>> ResolveBatchAsync(
            IReadOnlyList<(int storeId, string documentType, string channel)> requests,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<int?>>(requests.Select(_ => (int?)null).ToArray());
        }

        public Task<RoutingRule?> ResolveRuleAsync(
            int storeId,
            string documentType,
            string channel,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<RoutingRule?>(null);
        }
    }
}
