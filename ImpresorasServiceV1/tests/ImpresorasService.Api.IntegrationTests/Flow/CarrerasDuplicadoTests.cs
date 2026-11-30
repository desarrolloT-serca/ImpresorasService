extern alias worker;
using System.Reflection;
using ImpresorasService.Application.Abstractions;
using ImpresorasService.Application.Services;
using ImpresorasService.Domain;
using ImpresorasService.Domain.Entities;
using ImpresorasService.Infrastructure.Options;
using ImpresorasService.Infrastructure.Persistence;
using ImpresorasService.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Watchdog = worker::ImpresorasService.Worker.SpoolAcceptedWatchdogBackgroundService;
using WorkerLockState = worker::ImpresorasService.Worker.WorkerLockState;

namespace ImpresorasService.Api.IntegrationTests.Flow;

/// <summary>
/// Auditoría del 16/11/2026: tres caminos por los que un documento salía dos veces o en la impresora
/// equivocada (is-worker-1, 2 y 3). Cada prueba reproduce la carrera tal como se encontró.
/// </summary>
public sealed class CarrerasDuplicadoTests
{
    private static Printer Impresora(int id, DateTimeOffset now, bool conectada = true, int? reserva = null,
        int ippState = 3, string? motivos = null, string? host = null) => new()
    {
        PrinterId = id, PrinterName = "P" + id, SpoolQueue = "COLA" + id, Host = host, StoreId = 1, IsActive = true,
        CreatedAtUtc = now, UpdatedAtUtc = now, LastConnectionOk = conectada, LastConnectionCheckAtUtc = now,
        LastConnectionError = conectada ? null : "TCP timeout",
        IppState = ippState, IppStateReasons = motivos, IppCheckedAtUtc = now, BackupPrinterId = reserva
    };

    private static PrintJob Trabajo(Guid id, PrintJobStatus estado, int impresora, DateTimeOffset creado, DateTimeOffset tocado) => new()
    {
        JobId = id, SourceSystem = "T", ExternalJobId = "E" + id.ToString("N"), StoreId = 1, DocumentType = "A",
        Channel = "DEFAULT", PdfBlob = [0x25, 0x50, 0x44, 0x46], PdfSha256 = "x", Status = estado, PrinterId = impresora,
        CorrelationId = Guid.NewGuid(), CreatedAtUtc = creado, UpdatedAtUtc = tocado
    };

    private sealed class Spooler(Func<string, Task<PrintSpoolResult>> enviar) : IPrinterSpooler
    {
        public List<string> Colas { get; } = [];
        public async Task<PrintSpoolResult> SendToPrinterAsync(byte[] pdf, string cola, CancellationToken ct = default)
        {
            Colas.Add(cola);
            return await enviar(cola);
        }
    }

    private sealed class SinRegla : IRoutingResolver
    {
        public Task<int?> ResolvePrinterAsync(int s, string d, string c, CancellationToken ct = default) => Task.FromResult<int?>(null);
        public Task<IReadOnlyList<int?>> ResolveBatchAsync(IReadOnlyList<(int storeId, string documentType, string channel)> r, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<int?>>(r.Select(_ => (int?)null).ToArray());
        public Task<RoutingRule?> ResolveRuleAsync(int s, string d, string c, CancellationToken ct = default) => Task.FromResult<RoutingRule?>(null);
    }

    private sealed class Reglas : IDashboardThresholdRuleStore
    {
        public Task<ThresholdRuleSet> LoadAsync(CancellationToken ct) => Task.FromResult(ThresholdRuleSet.Default);
        public Task<IReadOnlyList<string>> SaveAsync(ThresholdRuleSet r, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class Ipp(Func<int, Task<IppQueryResult?>> porTrabajo, Func<string, IppQueryResult> impresora) : IIppConfirmationService
    {
        public Task<IppQueryResult> QueryPrinterStateAsync(string h, CancellationToken ct) => Task.FromResult(impresora(h));
        public Task<PrintSpoolResult?> PrintPdfAsync(string h, byte[] pdf, string n, bool img, CancellationToken ct) => throw new NotImplementedException();
        public Task<IppQueryResult?> QueryJobStateAsync(string h, int id, CancellationToken ct) => porTrabajo(id);
        public Task<CancelacionEnImpresora> CancelJobAsync(string h, int id, string n, CancellationToken ct) => Task.FromResult(CancelacionEnImpresora.Cancelado);
    }

    private static PrintExecutionService Worker(ImpresorasDbContext db, IPrinterSpooler spooler) => new(db, spooler,
        NullLogger<PrintExecutionService>.Instance,
        Options.Create(new PrintExecutionOptions { MaxAttempts = 4, BackoffSeconds = [15, 30, 60], TimeoutSeconds = 30 }),
        new SinRegla(), TimeProvider.System);

    private static Spooler Acepta() => new(_ => Task.FromResult(new PrintSpoolResult(true, null, null, false)));

    // is-worker-1: el Worker murió con el envío a medias y, al volver, la impresora sale sin conexión.
    // Antes: reintento y reenvío. Ahora: «Sin confirmar», sin volver a mandarlo.
    [Fact]
    public async Task PrintingColgado_ConLaImpresoraSinConexion_QuedaSinConfirmar_YNoSeReenvia()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var now = DateTimeOffset.UtcNow;
        setup.Db.Printers.Add(Impresora(1, now, conectada: false));
        var id = Guid.NewGuid();
        var trabajo = Trabajo(id, PrintJobStatus.Printing, 1, now.AddMinutes(-10), now.AddMinutes(-5));
        trabajo.AttemptCount = 1;
        setup.Db.PrintJobs.Add(trabajo);
        await setup.Db.SaveChangesAsync();

        var spooler = Acepta();
        await Worker(SqliteTestDbHelper.NewContext(setup.Connection), spooler).ExecuteBatchAsync(10);

        var fin = await SqliteTestDbHelper.NewContext(setup.Connection).PrintJobs.AsNoTracking().SingleAsync(j => j.JobId == id);
        Assert.Equal(PrintJobStatus.PrintedUnknown, fin.Status);
        Assert.Equal("PRINTING_INTERRUPTED", fin.LastErrorCode);
        Assert.Empty(spooler.Colas);
    }

    // is-worker-1, con la impresora desactivada: tampoco es «no salió» (ErrorFinal PRINTER_INVALID).
    [Fact]
    public async Task PrintingColgado_ConLaImpresoraDesactivada_QuedaSinConfirmar()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var now = DateTimeOffset.UtcNow;
        var impresora = Impresora(1, now);
        impresora.IsActive = false;
        setup.Db.Printers.Add(impresora);
        var id = Guid.NewGuid();
        setup.Db.PrintJobs.Add(Trabajo(id, PrintJobStatus.Printing, 1, now.AddMinutes(-10), now.AddMinutes(-5)));
        await setup.Db.SaveChangesAsync();

        await Worker(SqliteTestDbHelper.NewContext(setup.Connection), Acepta()).ExecuteBatchAsync(10);

        var fin = await SqliteTestDbHelper.NewContext(setup.Connection).PrintJobs.AsNoTracking().SingleAsync(j => j.JobId == id);
        Assert.Equal(PrintJobStatus.PrintedUnknown, fin.Status);
    }

    // is-worker-2: mientras el lote envía otro trabajo, el responsable desvía X a la reserva. X tiene que
    // salir por la reserva, nunca por la original.
    [Fact]
    public async Task DesviadoMientrasCorreElLote_SalePorLaReserva()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var now = DateTimeOffset.UtcNow;
        setup.Db.Printers.AddRange(
            Impresora(1, now, reserva: 2, ippState: 5, motivos: "media-empty-error"), // parada sin papel
            Impresora(2, now),
            Impresora(3, now));
        var a = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var x = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        setup.Db.PrintJobs.AddRange(
            Trabajo(a, PrintJobStatus.Routed, 3, now.AddSeconds(-20), now.AddSeconds(-20)),
            Trabajo(x, PrintJobStatus.Routed, 1, now.AddSeconds(-10), now.AddSeconds(-10)));
        await setup.Db.SaveChangesAsync();

        string? desvio = null;
        var spooler = new Spooler(async cola =>
        {
            if (cola == "COLA3")
                desvio = (await new DesvioService(SqliteTestDbHelper.NewContext(setup.Connection), new Reglas(), TimeProvider.System)
                    .DesviarAsync(x, "ERP 1 JEFE", false, default)).Codigo;
            return new PrintSpoolResult(true, null, null, false);
        });
        await Worker(SqliteTestDbHelper.NewContext(setup.Connection), spooler).ExecuteBatchAsync(10);

        Assert.Equal("Desviado", desvio);
        Assert.DoesNotContain("COLA1", spooler.Colas);
        // En este lote X ya no sale (el reclamo exige la impresora releída); en el siguiente, por la reserva.
        await Worker(SqliteTestDbHelper.NewContext(setup.Connection), spooler).ExecuteBatchAsync(10);
        Assert.Equal(["COLA3", "COLA2"], spooler.Colas);
        var fin = await SqliteTestDbHelper.NewContext(setup.Connection).PrintJobs.AsNoTracking().SingleAsync(j => j.JobId == x);
        Assert.Equal((PrintJobStatus.SpoolAccepted, 2), (fin.Status, fin.PrinterId));
    }

    // is-worker-3: mientras el vigilante pregunta a la original, X se desvía y la reserva lo acepta
    // (vuelve a estar SpoolAccepted). Lo que dijo la original («cancelado») no puede aplicarse a la reserva.
    [Fact]
    public async Task Vigilante_NoAplicaALaReservaLoQueDijoLaOriginal()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var now = DateTimeOffset.UtcNow;
        setup.Db.Printers.AddRange(
            Impresora(1, now, reserva: 2, ippState: 5, motivos: "media-empty-error", host: "10.0.0.1"),
            Impresora(2, now, host: "10.0.0.2"));
        var x = Guid.NewGuid();
        var trabajo = Trabajo(x, PrintJobStatus.SpoolAccepted, 1, now.AddMinutes(-1), now.AddSeconds(-20));
        trabajo.IppJobId = 77;
        setup.Db.PrintJobs.Add(trabajo);
        await setup.Db.SaveChangesAsync();

        var ipp = new Ipp(async _ =>
        {
            // Durante la consulta: desvío (cancela en la original) y el Worker lo manda a la reserva.
            await new DesvioService(SqliteTestDbHelper.NewContext(setup.Connection), new Reglas(), TimeProvider.System,
                    new Ipp(_ => Task.FromResult<IppQueryResult?>(null), _ => new IppQueryResult(IppOutcome.Unavailable)))
                .DesviarAsync(x, "ERP 1 JEFE", false, default);
            await Worker(SqliteTestDbHelper.NewContext(setup.Connection), Acepta()).ExecuteBatchAsync(10);
            return new IppQueryResult(IppOutcome.JobAborted, "IPP_JOB_CANCELED", "El trabajo se canceló en la impresora.");
        }, host => host == "10.0.0.1"
            ? new IppQueryResult(IppOutcome.PrinterStopped, "IPP_PRINTER_STOPPED", "sin papel")
            : new IppQueryResult(IppOutcome.PrinterProcessing));

        var servicios = new ServiceCollection();
        servicios.AddScoped(_ => SqliteTestDbHelper.NewContext(setup.Connection));
        var vigilante = new Watchdog(
            servicios.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PrintExecutionOptions()), ipp, NullLogger<Watchdog>.Instance, TimeProvider.System,
            new WorkerLockState());
        var unaVuelta = typeof(Watchdog).GetMethod("RunOnceAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)unaVuelta.Invoke(vigilante, [CancellationToken.None])!;

        var fin = await SqliteTestDbHelper.NewContext(setup.Connection).PrintJobs.AsNoTracking().SingleAsync(j => j.JobId == x);
        Assert.Equal((PrintJobStatus.SpoolAccepted, 2), (fin.Status, fin.PrinterId));
    }

    // Inanición del vigilante (c_88 §7): con más de 50 trabajos que hay que seguir esperando, más antiguos,
    // uno recién aceptado que ya salió tiene que confirmarse en la primera vuelta. Antes no entraba nunca.
    [Fact]
    public async Task Vigilante_ConfirmaUnoNuevoAunqueHayaMuchosEsperando()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var now = DateTimeOffset.UtcNow;
        setup.Db.Printers.AddRange(Impresora(1, now, host: "10.0.0.1"), Impresora(2, now, host: "10.0.0.2"));
        for (var i = 0; i < 60; i++)
        {
            var ocupado = Trabajo(Guid.NewGuid(), PrintJobStatus.SpoolAccepted, 1, now.AddMinutes(-3), now.AddMinutes(-2));
            ocupado.IppJobId = 100 + i;
            var vigilado = Trabajo(Guid.NewGuid(), PrintJobStatus.PrintedUnknown, 2, now.AddMinutes(-20), now.AddMinutes(-10));
            vigilado.LastErrorCode = Watchdog.ProcessingTimeout;
            setup.Db.PrintJobs.AddRange(ocupado, vigilado);
        }
        var nuevo = Guid.NewGuid();
        var trabajo = Trabajo(nuevo, PrintJobStatus.SpoolAccepted, 2, now.AddSeconds(-30), now.AddSeconds(-20));
        trabajo.IppJobId = 999;
        setup.Db.PrintJobs.Add(trabajo);
        await setup.Db.SaveChangesAsync();

        // Todo sigue imprimiéndose salvo el nuevo, que la impresora ya terminó.
        var ipp = new Ipp(id => Task.FromResult<IppQueryResult?>(new IppQueryResult(id == 999 ? IppOutcome.PrinterIdle : IppOutcome.PrinterProcessing)),
            _ => new IppQueryResult(IppOutcome.PrinterProcessing));
        var servicios = new ServiceCollection();
        servicios.AddScoped(_ => SqliteTestDbHelper.NewContext(setup.Connection));
        var vigilante = new Watchdog(servicios.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PrintExecutionOptions()), ipp, NullLogger<Watchdog>.Instance, TimeProvider.System, new WorkerLockState());
        await (Task)typeof(Watchdog).GetMethod("RunOnceAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vigilante, [CancellationToken.None])!;

        var fin = await SqliteTestDbHelper.NewContext(setup.Connection).PrintJobs.AsNoTracking().SingleAsync(j => j.JobId == nuevo);
        Assert.Equal(PrintJobStatus.PrintedConfirmed, fin.Status);
    }
}
