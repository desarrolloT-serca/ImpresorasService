using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ImpresorasService.Application.Abstractions;
using ImpresorasService.Api.IntegrationTests;
using ImpresorasService.Domain.Connectivity;
using ImpresorasService.Domain.Entities;
using ImpresorasService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ImpresorasService.Api.IntegrationTests.Controllers;

/// <summary>
/// Tests de integración para todos los estados posibles del CRUD de impresoras.
/// </summary>
public sealed class PrintersControllerTests : IntegrationTestBase
{
    public PrintersControllerTests(ApiWebApplicationFactory factory) : base(factory)
    {
    }

    private const int ConnectivityTestStoreId = 91;

    #region GET /api/printers

    [Fact]
    public async Task GetAll_WhenEmpty_Returns200AndEmptyArray()
    {
        await Factory.ResetDatabaseAsync();
        var response = await Client.GetAsync("/api/printers");

        response.EnsureSuccessStatusCode();
        var printers = await response.Content.ReadFromJsonAsync<List<PrinterDto>>();
        Assert.NotNull(printers);
        Assert.Empty(printers);
    }

    [Fact]
    public async Task GetAll_WithStoreIdFilter_ReturnsOnlyMatchingPrinters()
    {
        var q1 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var q2 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        await CreatePrinterAsync(N("P1"), q1, 1);
        await CreatePrinterAsync(N("P2"), q2, 2);

        var response = await Client.GetAsync("/api/printers?storeId=1");

        response.EnsureSuccessStatusCode();
        var printers = await response.Content.ReadFromJsonAsync<List<PrinterDto>>();
        Assert.NotNull(printers);
        Assert.Single(printers);
        Assert.Equal(1, printers[0].StoreId);
    }

    [Fact]
    public async Task GetAll_WithIsActiveFilter_ReturnsOnlyMatchingPrinters()
    {
        var q1 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var q2 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        await CreatePrinterAsync(N("P1"), q1, 1, isActive: true);
        await CreatePrinterAsync(N("P2"), q2, 2, isActive: false);

        var response = await Client.GetAsync("/api/printers?isActive=false");

        response.EnsureSuccessStatusCode();
        var printers = await response.Content.ReadFromJsonAsync<List<PrinterDto>>();
        Assert.NotNull(printers);
        Assert.Single(printers);
        Assert.False(printers[0].IsActive);
    }

    #endregion

    #region GET /api/printers/{id}

    [Fact]
    public async Task GetById_WhenExists_Returns200AndPrinter()
    {
        var q = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var created = await CreatePrinterAsync(N("P1"), q, 1);

        var response = await Client.GetAsync($"/api/printers/{created.PrinterId}");

        response.EnsureSuccessStatusCode();
        var printer = await response.Content.ReadFromJsonAsync<PrinterDto>();
        Assert.NotNull(printer);
        Assert.Equal(created.PrinterId, printer.PrinterId);
        Assert.Equal(N("P1"), printer.PrinterName);
        Assert.Equal(1, printer.StoreId);
    }

    [Fact]
    public async Task GetById_WhenNotExists_Returns404()
    {
        var response = await Client.GetAsync("/api/printers/99999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ERP_SERCA docs/72, mejoras 3 y 6: la API da desde cuándo y la ficha. Los días de tóner solo los da la Canon
    // (PaginasImpresasTests).
    [Fact]
    public async Task GetById_DaLaFicha()
    {
        var created = await CreatePrinterAsync(N("P-Toner"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], 1,
            host: $"10.3.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}");
        var ahora = DateTimeOffset.UtcNow;
        await UpdatePrinterAsync(created.PrinterId, p =>
        {
            var e = new IppEstadoImpresora(3, "opc-life-over-warning", null, 0,
                [new IppConsumible("BK", null, "toner", 30, 7)], "Brother MFC-L2710DW series", null)
            {
                Firmware = "1.05",
                EncendidaSegundos = 3600,
                Bandejas = [new IppBandeja("TRAY1", 250, -3)]
            };
            IppEstadoImpresora.AplicarA(p, e, ahora, ahora.AddHours(-3));
        });
        var dto = await Client.GetFromJsonAsync<JsonElement>($"/api/printers/{created.PrinterId}");

        // Sin estimación de la Canon no hay previsión: el cálculo propio se quitó con su historial.
        Assert.Equal(JsonValueKind.Null, dto.GetProperty("tonerDaysLeft").ValueKind);
        Assert.Equal("1.05", dto.GetProperty("ippFirmware").GetString());
        Assert.Equal("TRAY1", dto.GetProperty("ippTrays")[0].GetProperty("nombre").GetString());
        Assert.True(dto.GetProperty("ippStateSinceUtc").GetDateTimeOffset() < ahora.AddHours(-2));
        Assert.True(dto.GetProperty("ippUpSinceUtc").GetDateTimeOffset() < ahora.AddMinutes(-59));
    }

    // R3: la cola de la impresora, sin IP, lo dice sin llamar a nadie.
    [Fact]
    public async Task Jobs_SinIp_LoDice()
    {
        var created = await CreatePrinterAsync(N("P-Cola"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], 1);

        var r = await Client.GetFromJsonAsync<JsonElement>($"/api/printers/{created.PrinterId}/jobs");

        Assert.False(r.GetProperty("respondio").GetBoolean());
        Assert.Contains("no tiene IP", r.GetProperty("mensaje").GetString());
        Assert.Equal(0, r.GetProperty("trabajos").GetArrayLength());
    }

    // Sin IP no se puede identificar: lo dice sin llamar a nadie.
    [Fact]
    public async Task Identify_SinIp_LoDice()
    {
        var created = await CreatePrinterAsync(N("P-Ident"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], 1);

        var r = await (await Client.PostAsJsonAsync($"/api/printers/{created.PrinterId}/identify", new { }))
            .Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(JsonValueKind.Null, r.GetProperty("identified").ValueKind);
        Assert.Contains("no tiene IP", r.GetProperty("message").GetString());
    }

    [Fact]
    public async Task GetAll_ReturnsCalculatedConnectivityFields()
    {
        await SeedStoreAsync(ConnectivityTestStoreId, isActive: true);
        var uncheckedPrinter = await CreatePrinterAsync(N("P-Unchecked"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], ConnectivityTestStoreId);
        var noHostPrinter = await CreatePrinterAsync(N("P-NoHost"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], ConnectivityTestStoreId);
        var okPrinter = await CreatePrinterAsync(N("P-Ok"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], ConnectivityTestStoreId);
        var errorPrinter = await CreatePrinterAsync(N("P-Error"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], ConnectivityTestStoreId);
        var inactivePrinter = await CreatePrinterAsync(N("P-Inactive"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], ConnectivityTestStoreId, isActive: false);

        await UpdatePrinterAsync(noHostPrinter.PrinterId, printer =>
        {
            printer.LastConnectionError = PrinterConnectivityState.HostNotConfiguredError;
        });
        await UpdatePrinterAsync(okPrinter.PrinterId, printer =>
        {
            printer.LastConnectionOk = true;
            printer.LastConnectionCheckAtUtc = DateTimeOffset.UtcNow;
            printer.LastConnectionTransport = "tcp/9100";
            printer.ConnectionFailuresStreak = 0;
        });
        await UpdatePrinterAsync(errorPrinter.PrinterId, printer =>
        {
            printer.LastConnectionOk = false;
            printer.LastConnectionCheckAtUtc = DateTimeOffset.UtcNow;
            printer.LastConnectionError = PrinterConnectivityState.NoConnectionError;
            printer.ConnectionFailuresStreak = 2;
        });

        var response = await Client.GetAsync($"/api/printers?storeId={ConnectivityTestStoreId}");

        response.EnsureSuccessStatusCode();
        var printers = await response.Content.ReadFromJsonAsync<List<PrinterDto>>();
        Assert.NotNull(printers);
        var byId = printers.ToDictionary(x => x.PrinterId);

        Assert.Equal("unchecked", byId[uncheckedPrinter.PrinterId].ConnectivityStatus);
        Assert.Equal("No comprobada", byId[uncheckedPrinter.PrinterId].ConnectivityLabel);
        Assert.Equal("warning", byId[uncheckedPrinter.PrinterId].ConnectivitySeverity);

        Assert.Equal("no_host", byId[noHostPrinter.PrinterId].ConnectivityStatus);
        Assert.Equal("Sin host", byId[noHostPrinter.PrinterId].ConnectivityLabel);
        Assert.Equal("warning", byId[noHostPrinter.PrinterId].ConnectivitySeverity);

        Assert.Equal("ok", byId[okPrinter.PrinterId].ConnectivityStatus);
        Assert.Equal("OK", byId[okPrinter.PrinterId].ConnectivityLabel);
        Assert.Equal("healthy", byId[okPrinter.PrinterId].ConnectivitySeverity);

        Assert.Equal("error", byId[errorPrinter.PrinterId].ConnectivityStatus);
        Assert.Equal("Error", byId[errorPrinter.PrinterId].ConnectivityLabel);
        Assert.Equal("critical", byId[errorPrinter.PrinterId].ConnectivitySeverity);

        Assert.Equal("inactive", byId[inactivePrinter.PrinterId].ConnectivityStatus);
        Assert.Equal("Inactiva", byId[inactivePrinter.PrinterId].ConnectivityLabel);
        Assert.Equal("neutral", byId[inactivePrinter.PrinterId].ConnectivitySeverity);
    }

    #endregion

    #region POST /api/printers/{id}/netconnection

    [Fact]
    public async Task NetConnection_WhenPersistFalse_DoesNotUpdateConnectivityTelemetry()
    {
        await SeedStoreAsync(ConnectivityTestStoreId, isActive: true);
        var created = await CreatePrinterAsync(N("P-NoPersist"), $"LocalQueue-{Guid.NewGuid():N}", ConnectivityTestStoreId);

        var response = await Client.PostAsJsonAsync($"/api/printers/{created.PrinterId}/netconnection", new { });

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<NetConnectionDto>();
        Assert.NotNull(result);
        Assert.False(result.Reachable);
        Assert.Equal("no_host", result.ConnectivityStatus);

        var persisted = await FindPrinterAsync(created.PrinterId);
        Assert.NotNull(persisted);
        Assert.Null(persisted.LastConnectionCheckAtUtc);
        Assert.Null(persisted.LastConnectionOk);
        Assert.Equal(0, persisted.ConnectionFailuresStreak);
    }

    [Fact]
    public async Task NetConnection_WhenPersistTrueAndHostMissing_StoresNoHostWithoutIncreasingStreak()
    {
        await SeedStoreAsync(ConnectivityTestStoreId, isActive: true);
        var created = await CreatePrinterAsync(N("P-PersistNoHost"), $"LocalQueue-{Guid.NewGuid():N}", ConnectivityTestStoreId);

        var response = await Client.PostAsJsonAsync($"/api/printers/{created.PrinterId}/netconnection?persist=true", new { });

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<NetConnectionDto>();
        Assert.NotNull(result);
        Assert.Equal("no_host", result.ConnectivityStatus);
        Assert.Equal(PrinterConnectivityState.HostNotConfiguredError, result.Error);

        var persisted = await FindPrinterAsync(created.PrinterId);
        Assert.NotNull(persisted);
        Assert.False(persisted.LastConnectionOk);
        Assert.NotNull(persisted.LastConnectionCheckAtUtc);
        Assert.Equal(0, persisted.ConnectionFailuresStreak);
        Assert.Equal(PrinterConnectivityState.HostNotConfiguredError, persisted.LastConnectionError);
    }

    [Fact]
    public async Task NetConnection_WhenPersistTrueAndConnectionFails_IncrementsStreakAndStoresCompactError()
    {
        await SeedStoreAsync(ConnectivityTestStoreId, isActive: true);
        var created = await CreatePrinterAsync(
            N("P-PersistError"),
            $"\\\\srv\\q{Guid.NewGuid():N}"[..30],
            ConnectivityTestStoreId);
        // Dato heredado: la API ya no deja dar de alta una IP así.
        await UpdatePrinterAsync(created.PrinterId, printer =>
        {
            printer.Host = "256.256.256.256";
            printer.ConnectionFailuresStreak = 2;
        });

        var response = await Client.PostAsJsonAsync($"/api/printers/{created.PrinterId}/netconnection?persist=true", new { });

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<NetConnectionDto>();
        Assert.NotNull(result);
        Assert.Equal("error", result.ConnectivityStatus);
        Assert.Equal(PrinterConnectivityState.NoConnectionError, result.Error);

        var persisted = await FindPrinterAsync(created.PrinterId);
        Assert.NotNull(persisted);
        Assert.False(persisted.LastConnectionOk);
        Assert.NotNull(persisted.LastConnectionCheckAtUtc);
        Assert.Equal(3, persisted.ConnectionFailuresStreak);
        Assert.Equal(PrinterConnectivityState.NoConnectionError, persisted.LastConnectionError);
    }

    [Fact]
    public void ApplyProbeResult_WhenReachable_ResetsConnectivityTelemetry()
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var printer = new Printer
        {
            IsActive = true,
            ConnectionFailuresStreak = 8,
            LastConnectionOk = false,
            LastConnectionError = PrinterConnectivityState.NoConnectionError
        };

        PrinterConnectivityState.ApplyProbeResult(printer, true, "tcp/9100", null, checkedAt);

        Assert.True(printer.LastConnectionOk);
        Assert.Equal(0, printer.ConnectionFailuresStreak);
        Assert.Equal(checkedAt, printer.LastConnectionCheckAtUtc);
        Assert.Equal("tcp/9100", printer.LastConnectionTransport);
        Assert.Null(printer.LastConnectionError);
    }

    [Fact]
    public void ApplyProbeResult_FallaDesdeElPrimerFalloSinInterrupcion()
    {
        // El «Desde» de las incidencias: la fecha del primer fallo, aunque pase de sin host a sin
        // conexión, y nada en cuanto responde.
        var t0 = DateTimeOffset.UtcNow;
        var printer = new Printer { IsActive = true };

        PrinterConnectivityState.ApplyProbeResult(printer, false, null, PrinterConnectivityState.HostNotConfiguredError, t0);
        PrinterConnectivityState.ApplyProbeResult(printer, false, null, PrinterConnectivityState.NoConnectionError, t0.AddSeconds(30));
        Assert.Equal(t0, printer.ConnectionFailingSinceUtc);

        PrinterConnectivityState.ApplyProbeResult(printer, true, "tcp/9100", null, t0.AddSeconds(60));
        Assert.Null(printer.ConnectionFailingSinceUtc);

        PrinterConnectivityState.ApplyProbeResult(printer, false, null, PrinterConnectivityState.NoConnectionError, t0.AddSeconds(90));
        Assert.Equal(t0.AddSeconds(90), printer.ConnectionFailingSinceUtc);
    }

    #endregion

    #region POST /api/printers

    [Fact]
    public async Task Create_WithValidData_Returns201AndCreatedPrinter()
    {
        var spool = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var request = new { printerName = N("P1"), spoolQueue = spool, storeId = 1, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var printer = await response.Content.ReadFromJsonAsync<PrinterDto>();
        Assert.NotNull(printer);
        Assert.True(printer.PrinterId > 0);
        Assert.Equal(N("P1"), printer.PrinterName);
        Assert.Equal(spool, printer.SpoolQueue);
        Assert.Equal(1, printer.StoreId);
    }

    [Fact]
    public async Task Create_TrimsFieldsAndEmptyCapabilitiesBecomesNull()
    {
        var spool = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var request = new
        {
            printerName = $"  {N("P1")}  ",
            spoolQueue = $"  {spool}  ",
            host = $"  srv-{_prueba}  ",
            storeId = 1,
            isActive = true,
            capabilitiesJson = "   "
        };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var printer = await response.Content.ReadFromJsonAsync<PrinterDto>();
        Assert.NotNull(printer);
        Assert.Equal(N("P1"), printer.PrinterName);
        Assert.Equal(spool, printer.SpoolQueue);
        Assert.Equal($"srv-{_prueba}", printer.Host);
        Assert.Null(printer.CapabilitiesJson);
    }

    [Fact]
    public async Task Create_WithBlankPrinterName_Returns400()
    {
        var request = new { printerName = "   ", spoolQueue = "\\\\srv\\q1", storeId = 1, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_WithBlankSpoolQueue_Returns400()
    {
        var request = new { printerName = N("P1"), spoolQueue = "   ", storeId = 1, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // Se imprime primero por IP: con IP, la cola de Windows es opcional (26/10/2026).
    [Fact]
    public async Task Create_WithHostAndNoSpoolQueue_Returns201()
    {
        var host = $"10.9.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}";
        var request = new { printerName = N("Solo IP"), spoolQueue = "", host, storeId = 1, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var printer = await response.Content.ReadFromJsonAsync<PrinterDto>();
        Assert.Null(printer!.SpoolQueue);
        Assert.Equal(host, printer.Host);
    }

    [Fact]
    public async Task Create_WithInvalidCapabilitiesJson_Returns400()
    {
        var request = new
        {
            printerName = N("P1"),
            spoolQueue = "\\\\srv\\q1",
            storeId = 1,
            isActive = true,
            capabilitiesJson = "{invalid"
        };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_WithDuplicateStoreIdAndSpoolQueue_Returns409()
    {
        var spool = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        await CreatePrinterAsync(N("P1"), spool, 1);
        var request = new { printerName = N("P2"), spoolQueue = spool, storeId = 1, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Create_WithUnknownStore_Returns400()
    {
        var spool = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var request = new { printerName = N("P1"), spoolQueue = spool, storeId = 99999, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_WithInactiveStore_Returns400()
    {
        await SeedStoreAsync(97, isActive: false);
        var spool = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var request = new { printerName = N("P1"), spoolQueue = spool, storeId = 97, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // Se imprime por ipp://{host}:631: con estas, la impresora no recibía nada.
    [Theory]
    [InlineData(".")]
    [InlineData("http://10.0.0.5")]
    [InlineData("10.0.0.5:9100")]
    [InlineData("192.168.1.300")]
    [InlineData("10.0.0")]
    [InlineData("10.0.0.5/ipp")]
    public async Task Create_WithInvalidHost_Returns400(string host)
    {
        var request = new { printerName = N("P1"), spoolQueue = "", host, storeId = 1, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    /// Dos impresoras activas no pueden tener la misma IP (aunque sea de otra tienda o cambien las
    /// mayúsculas). Una de baja sí: al sustituir una impresora, la vieja se queda con su IP.
    /// </summary>
    [Fact]
    public async Task Create_WithSameIpAsAnotherActivePrinter_Returns409_ButInactiveIsAllowed()
    {
        var host = $"pr-{_prueba}.local";
        await CreatePrinterAsync(N("P1"), "", 1, host: host);

        var otraTienda = await Client.PostAsJsonAsync("/api/printers",
            new { printerName = N("P2"), spoolQueue = "", host = host.ToUpperInvariant(), storeId = 2, isActive = true });
        var deBaja = await Client.PostAsJsonAsync("/api/printers",
            new { printerName = N("P3"), spoolQueue = "", host, storeId = 1, isActive = false });

        Assert.Equal(HttpStatusCode.Conflict, otraTienda.StatusCode);
        Assert.Equal(HttpStatusCode.Created, deBaja.StatusCode);
    }

    [Fact]
    public async Task Create_WithSameNameInTheStore_Returns409()
    {
        await CreatePrinterAsync(N("P1"), $"\\\\srv\\q{Guid.NewGuid():N}"[..30], 1);
        var request = new { printerName = $" {N("p1").ToUpperInvariant()} ", spoolQueue = $"\\\\srv\\q{Guid.NewGuid():N}"[..30], storeId = 1, isActive = true };

        var response = await Client.PostAsJsonAsync("/api/printers", request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    #endregion

    #region PUT /api/printers/{id}

    /// <summary>
    /// Las reglas de una tienda solo mandan a impresoras suyas: si la impresora pasara a otra tienda,
    /// esas reglas imprimirían allí.
    /// </summary>
    [Fact]
    public async Task Update_MovingToAnotherStoreWithRulesOfItsStore_Returns409()
    {
        var queue = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var created = await CreatePrinterAsync(N("P1"), queue, 1);
        (await Client.PostAsJsonAsync("/api/routingrules", new
        {
            priority = Random.Shared.Next(1_000, 1_000_000_000), storeId = (int?)1, documentType = "T", printerId = created.PrinterId,
            isActive = true, createdBy = "test"
        })).EnsureSuccessStatusCode();

        var response = await Client.PutAsJsonAsync($"/api/printers/{created.PrinterId}",
            new { printerName = N("P1"), spoolQueue = queue, storeId = 2, isActive = true });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Update_WhenExists_Returns200AndUpdatedPrinter()
    {
        var q1 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var q2 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var created = await CreatePrinterAsync(N("P1"), q1, 1);
        var request = new { printerName = N("P1-Updated"), spoolQueue = q2, storeId = 1, isActive = true };

        var response = await Client.PutAsJsonAsync($"/api/printers/{created.PrinterId}", request);

        response.EnsureSuccessStatusCode();
        var printer = await response.Content.ReadFromJsonAsync<PrinterDto>();
        Assert.NotNull(printer);
        Assert.Equal(N("P1-Updated"), printer.PrinterName);
        Assert.Equal(q2, printer.SpoolQueue);
    }

    [Fact]
    public async Task Update_WhenNotExists_Returns404()
    {
        var request = new { printerName = N("P1"), spoolQueue = "\\\\srv\\q1", storeId = 1, isActive = true };

        var response = await Client.PutAsJsonAsync("/api/printers/99999", request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Update_WithDuplicateStoreIdAndSpoolQueue_Returns409()
    {
        var q1 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var q2 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        await CreatePrinterAsync(N("P1"), q1, 1);
        var p2 = await CreatePrinterAsync(N("P2"), q2, 1);
        var request = new { printerName = N("P2"), spoolQueue = q1, storeId = 1, isActive = true };

        var response = await Client.PutAsJsonAsync($"/api/printers/{p2.PrinterId}", request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Theory]
    [InlineData(true, null)]      // host nuevo: el Worker vuelve a descubrir IPP
    [InlineData(false, true)]     // mismo host: se conserva lo ya descubierto
    public async Task Update_ResetsIppSupportedOnlyWhenHostChanges_AndKeepsConnectivityTelemetry(bool changeHost, bool? expectedIpp)
    {
        var queue = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var host = $"10.1.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}";
        var newHost = changeHost ? $"10.2.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}" : host;
        var created = await CreatePrinterAsync(N("P-Ipp"), queue, 1, host: host);
        await UpdatePrinterAsync(created.PrinterId, printer =>
        {
            printer.IppSupported = true;
            printer.ConnectionFailuresStreak = 2;
            printer.LastConnectionTransport = "tcp/9100";
            IppEstadoImpresora.AplicarA(printer, new IppEstadoImpresora(3, null, null, 0,
                [new IppConsumible("BK", null, "toner", 83, 7)], "Canon imageFORCE 1643", null), DateTimeOffset.UtcNow);
        });
        var request = new { printerName = N("P-Ipp-2"), spoolQueue = queue, host = newHost, storeId = 1, isActive = true };

        var response = await Client.PutAsJsonAsync($"/api/printers/{created.PrinterId}", request);

        response.EnsureSuccessStatusCode();
        var stored = await FindPrinterAsync(created.PrinterId);
        Assert.NotNull(stored);
        Assert.Equal(N("P-Ipp-2"), stored.PrinterName);
        Assert.Equal(newHost, stored.Host);
        Assert.Equal(expectedIpp, stored.IppSupported);
        // El estado IPP era de la impresora del host anterior.
        Assert.Equal(changeHost ? null : 3, stored.IppState);
        Assert.Equal(changeHost ? null : "Canon imageFORCE 1643", stored.IppMakeAndModel);
        var dto = await Client.GetFromJsonAsync<JsonElement>($"/api/printers/{created.PrinterId}");
        if (changeHost)
            Assert.Equal(JsonValueKind.Null, dto.GetProperty("ippMarkers").ValueKind);
        else
            Assert.Equal(83, dto.GetProperty("ippMarkers")[0].GetProperty("nivel").GetInt32());
        // La telemetría la escribe el Worker: editar la impresora no debe pisarla.
        Assert.Equal(2, stored.ConnectionFailuresStreak);
        Assert.Equal("tcp/9100", stored.LastConnectionTransport);
    }

    [Fact]
    public async Task Update_WithUnknownStore_Returns400()
    {
        var q1 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var q2 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var created = await CreatePrinterAsync(N("P1"), q1, 1);
        var request = new { printerName = N("P1"), spoolQueue = q2, storeId = 99999, isActive = true };

        var response = await Client.PutAsJsonAsync($"/api/printers/{created.PrinterId}", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Update_WithBlankPrinterName_Returns400()
    {
        var q1 = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var created = await CreatePrinterAsync(N("P1"), q1, 1);
        var request = new { printerName = "   ", spoolQueue = q1, storeId = 1, isActive = true };

        var response = await Client.PutAsJsonAsync($"/api/printers/{created.PrinterId}", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    #endregion

    #region DELETE /api/printers/{id}

    [Fact]
    public async Task Delete_WhenExistsAndNoRules_Returns204()
    {
        var spool = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var created = await CreatePrinterAsync(N("P1"), spool, 1);

        var response = await Client.DeleteAsync($"/api/printers/{created.PrinterId}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var getResponse = await Client.GetAsync($"/api/printers/{created.PrinterId}");
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
    }

    // PostgreSQL no tiene claves foráneas (scripts/sql/crear-esquema.sql): sin la comprobación en
    // el controlador, la impresora se borraba y sus reglas se quedaban apuntando a la nada. Aquí
    // se apagan las de SQLite para probar lo mismo que pasa en producción.
    [Fact]
    public async Task Delete_WhenRulesUseIt_Returns409AndKeepsPrinter()
    {
        var spool = $"\\\\srv\\q{Guid.NewGuid():N}"[..30];
        var created = await CreatePrinterAsync(N("P1"), spool, 1);
        var rule = await Client.PostAsJsonAsync("/api/routingrules",
            new { priority = 1, storeId = 1, printerId = created.PrinterId });
        rule.EnsureSuccessStatusCode();
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImpresorasDbContext>().Database;

        HttpResponseMessage response;
        await db.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
        try
        {
            response = await Client.DeleteAsync($"/api/printers/{created.PrinterId}");
        }
        finally
        {
            // La conexión es la de toda la clase: el resto de pruebas las necesitan.
            await db.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
        }

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var getResponse = await Client.GetAsync($"/api/printers/{created.PrinterId}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
    }

    [Fact]
    public async Task Delete_WhenNotExists_Returns404()
    {
        var response = await Client.DeleteAsync("/api/printers/99999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion

    #region PUT /api/printers/{id}/backup (ERP_SERCA docs/75, F1)

    private static string Cola() => $"\\\\srv\\q{Guid.NewGuid():N}"[..30];

    private Task<HttpResponseMessage> PonerReservaAsync(int id, int? reserva) =>
        Client.PutAsJsonAsync($"/api/printers/{id}/backup", new { backupPrinterId = reserva });

    [Fact]
    public async Task Reserva_DeLaMismaTienda_SeGuardaYSeQuitaConNull()
    {
        var a = await CreatePrinterAsync(N("A"), Cola(), 1);
        var b = await CreatePrinterAsync(N("B"), Cola(), 1);

        var puesta = await PonerReservaAsync(a.PrinterId, b.PrinterId);
        puesta.EnsureSuccessStatusCode();
        Assert.Equal(b.PrinterId, (await puesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("backupPrinterId").GetInt32());
        Assert.Equal(b.PrinterId, (await FindPrinterAsync(a.PrinterId))!.BackupPrinterId);

        (await PonerReservaAsync(a.PrinterId, null)).EnsureSuccessStatusCode();
        Assert.Null((await FindPrinterAsync(a.PrinterId))!.BackupPrinterId);
    }

    [Fact]
    public async Task Reserva_DeOtraTiendaElla_MismaDesactivadaOInexistente_400()
    {
        var a = await CreatePrinterAsync(N("A"), Cola(), 1);
        var otraTienda = await CreatePrinterAsync(N("C"), Cola(), 2);
        var desactivada = await CreatePrinterAsync(N("D"), Cola(), 1, isActive: false);

        foreach (var reserva in new[] { otraTienda.PrinterId, a.PrinterId, desactivada.PrinterId, 99999 })
            Assert.Equal(HttpStatusCode.BadRequest, (await PonerReservaAsync(a.PrinterId, reserva)).StatusCode);
        Assert.Null((await FindPrinterAsync(a.PrinterId))!.BackupPrinterId);
        Assert.Equal(HttpStatusCode.NotFound, (await PonerReservaAsync(99999, null)).StatusCode);

        // La base es de todas las pruebas: GetAll_WithIsActiveFilter cuenta las desactivadas.
        (await Client.DeleteAsync($"/api/printers/{desactivada.PrinterId}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Reserva_AlCambiarDeTienda_SeQuitanLaSuyaYLasQueApuntanAElla()
    {
        var a = await CreatePrinterAsync(N("A"), Cola(), 1);
        var b = await CreatePrinterAsync(N("B"), Cola(), 1);
        var c = await CreatePrinterAsync(N("C"), Cola(), 1);
        (await PonerReservaAsync(a.PrinterId, b.PrinterId)).EnsureSuccessStatusCode();
        (await PonerReservaAsync(c.PrinterId, a.PrinterId)).EnsureSuccessStatusCode();

        var movida = await Client.PutAsJsonAsync($"/api/printers/{a.PrinterId}",
            new { printerName = a.PrinterName, spoolQueue = a.SpoolQueue, host = a.Host, storeId = 2, isActive = true });
        movida.EnsureSuccessStatusCode();

        Assert.Null((await FindPrinterAsync(a.PrinterId))!.BackupPrinterId);
        Assert.Null((await FindPrinterAsync(c.PrinterId))!.BackupPrinterId);
    }

    [Fact]
    public async Task Reserva_EditarSinCambiarDeTienda_LaConserva()
    {
        // La web de IS edita sin conocer la reserva: no la puede borrar.
        var a = await CreatePrinterAsync(N("A"), Cola(), 1);
        var b = await CreatePrinterAsync(N("B"), Cola(), 1);
        (await PonerReservaAsync(a.PrinterId, b.PrinterId)).EnsureSuccessStatusCode();

        (await Client.PutAsJsonAsync($"/api/printers/{a.PrinterId}",
            new { printerName = N("A2"), spoolQueue = a.SpoolQueue, host = a.Host, storeId = 1, isActive = true }))
            .EnsureSuccessStatusCode();

        Assert.Equal(b.PrinterId, (await FindPrinterAsync(a.PrinterId))!.BackupPrinterId);
    }

    [Fact]
    public async Task Reserva_AlBorrarLaReserva_QuedaSin()
    {
        var a = await CreatePrinterAsync(N("A"), Cola(), 1);
        var b = await CreatePrinterAsync(N("B"), Cola(), 1);
        (await PonerReservaAsync(a.PrinterId, b.PrinterId)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"/api/printers/{b.PrinterId}")).StatusCode);

        Assert.Null((await FindPrinterAsync(a.PrinterId))!.BackupPrinterId);
    }

    #endregion

    #region Helpers

    // xUnit crea la clase en cada prueba: nombres propios de cada una, que comparten base de datos.
    private readonly string _prueba = Guid.NewGuid().ToString("N")[..6];
    private string N(string nombre) => $"{nombre}-{_prueba}";

    private async Task<PrinterDto> CreatePrinterAsync(
        string name,
        string spoolQueue,
        int storeId,
        bool isActive = true,
        string? host = null)
    {
        var request = new { printerName = name, spoolQueue, host, storeId, isActive };
        var response = await Client.PostAsJsonAsync("/api/printers", request);
        response.EnsureSuccessStatusCode();
        var printer = await response.Content.ReadFromJsonAsync<PrinterDto>();
        Assert.NotNull(printer);
        return printer;
    }

    private async Task UpdatePrinterAsync(int printerId, Action<Printer> update)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImpresorasDbContext>();
        var printer = await db.Printers.FindAsync(printerId);
        Assert.NotNull(printer);
        update(printer);
        await db.SaveChangesAsync();
    }

    private async Task<Printer?> FindPrinterAsync(int printerId)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImpresorasDbContext>();
        return await db.Printers.FindAsync(printerId);
    }

    private async Task SeedStoreAsync(int storeId, bool isActive)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImpresorasDbContext>();
        var store = await db.Stores.FindAsync(storeId);
        if (store is null)
        {
            db.Stores.Add(new Store
            {
                StoreId = storeId,
                Name = $"Store {storeId}",
                IsActive = isActive,
            });
        }
        else
        {
            store.IsActive = isActive;
        }

        await db.SaveChangesAsync();
    }

    private sealed record PrinterDto(
        int PrinterId,
        string PrinterName,
        string? SpoolQueue,
        string? Host,
        int StoreId,
        bool IsActive,
        string? CapabilitiesJson,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset UpdatedAtUtc,
        int ConnectionFailuresStreak,
        bool? LastConnectionOk,
        DateTimeOffset? LastConnectionCheckAtUtc,
        string? LastConnectionTransport,
        string? LastConnectionError,
        string ConnectivityStatus,
        string ConnectivityLabel,
        string ConnectivitySeverity,
        string? ConnectivityDetail);

    private sealed record NetConnectionDto(
        bool Reachable,
        int? LatencyMs,
        string? Transport,
        string? Error,
        string? Detail,
        string ConnectivityStatus,
        string ConnectivityLabel,
        string ConnectivitySeverity);

    #endregion
}
