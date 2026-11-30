using System.Net;
using System.Net.Http.Json;
using ImpresorasService.Application.Abstractions;
using ImpresorasService.Application.Services;
using ImpresorasService.Infrastructure;
using ImpresorasService.Infrastructure.Adapters;
using ImpresorasService.Infrastructure.Persistence;
using ImpresorasService.Infrastructure.Repositories;
using ImpresorasService.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ImpresorasService.Api.IntegrationTests.Controllers;

/// <summary>
/// Tipos de documento, canales y orígenes cerrados, y el documento en el trabajo (ERP_SERCA
/// docs/impresion/c_88, D-88.4, D-88.16 y D-88.17).
/// </summary>
public sealed class CatalogosTests : IntegrationTestBase
{
    public CatalogosTests(ApiWebApplicationFactory factory) : base(factory)
    {
    }

    [Fact]
    public async Task El_catalogo_da_los_valores_y_marca_los_transitorios()
    {
        var catalogo = await Client.GetFromJsonAsync<CatalogoDto>("/api/catalog");

        Assert.NotNull(catalogo);
        Assert.Equal(["A", "AB", "C", "P", "T"], catalogo.DocumentTypes.Select(t => t.Code));
        Assert.False(catalogo.Channels.Single(c => c.Code == "DEFAULT").IsActive);
        Assert.True(catalogo.Channels.Single(c => c.Code == "CARROCERIA").IsActive);
        Assert.False(catalogo.SourceSystems.Single(s => s.Code == "ERP").IsActive);
    }

    [Theory]
    [InlineData("TICKET", null)]
    [InlineData("ALBARAN", null)]
    [InlineData("A", "WEB")]
    [InlineData("A", "DEFAULT")] // transitorio: no se admite en reglas nuevas
    public async Task Una_regla_con_un_valor_fuera_del_catalogo_se_rechaza(string tipo, string? canal)
    {
        var printer = await CrearImpresoraAsync();

        var response = await Client.PostAsJsonAsync("/api/routingrules", new
        {
            priority = Random.Shared.Next(1_000, 1_000_000_000), storeId = (int?)1, documentType = tipo, channel = canal,
            printerId = printer, isActive = true, createdBy = "test"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Una_regla_se_guarda_con_el_codigo_normalizado()
    {
        var printer = await CrearImpresoraAsync();

        var response = await Client.PostAsJsonAsync("/api/routingrules", new
        {
            priority = Random.Shared.Next(1_000, 1_000_000_000), storeId = (int?)1, documentType = " ab ", channel = "tienda",
            printerId = printer, isActive = true, createdBy = "test"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var regla = await response.Content.ReadFromJsonAsync<ReglaDto>();
        Assert.Equal("AB", regla!.DocumentType);
        Assert.Equal("TIENDA", regla.Channel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("TICKET")]
    public async Task Una_prueba_sin_tipo_o_con_uno_fuera_del_catalogo_se_rechaza(string? tipo)
    {
        var response = await Client.PostAsJsonAsync("/api/sourceprintjobs/test", new
        {
            externalJobId = $"PRUEBA-{Guid.NewGuid():N}", storeId = 1, documentType = tipo
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Una_prueba_sin_origen_ni_canal_entra_como_PRUEBA_y_GENERAL()
    {
        var id = $"PRUEBA-{Guid.NewGuid():N}";

        (await Client.PostAsJsonAsync("/api/sourceprintjobs/test", new { externalJobId = id, storeId = 1, documentType = "a" }))
            .EnsureSuccessStatusCode();

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImpresorasDbContext>();
        var fila = await db.SourcePrintJobs.AsNoTracking().SingleAsync(x => x.ExternalJobId == id);
        Assert.Equal(("PRUEBA", "A", "GENERAL"), (fila.SourceSystem, fila.DocumentType, fila.Channel));
    }

    // Lo que dice la fila llega a la cola: el origen (antes se sustituía por Source:SourceSystem) y el
    // documento (empresa, tipo, número y papel).
    [Fact]
    public async Task La_ingesta_respeta_el_origen_y_copia_el_documento()
    {
        using var setup = SqliteTestDbHelper.CreateOpenSqliteInMemory();
        var db = setup.Db;
        db.SourcePrintJobs.Add(new SourcePrintJobRecord
        {
            Id = 1, SourceSystem = "ERPWEB", ExternalJobId = "1-A-20430004-alb_albaran_a4_nuevo", StoreId = 1,
            DocumentType = "A", Channel = "CALLCENTER", CodEmp = 1, NumDocumento = 20430004, Papel = "alb_albaran_a4_nuevo",
            PdfBlob = MinimalPdf.Bytes, CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var adapter = new ErpJobSourceAdapter(
            Microsoft.Extensions.Options.Options.Create(new Infrastructure.Options.SourceOptions { SourceSystem = "ERP" }),
            db, NullLogger<ErpJobSourceAdapter>.Instance, TimeProvider.System);
        var ingestion = new IngestionService(adapter, new PrintJobRepository(db),
            new RoutingService(db, new RoutingResolver(db)), NullLogger<IngestionService>.Instance, TimeProvider.System);

        await ingestion.IngestBatchAsync(10, default);

        var job = await db.PrintJobs.AsNoTracking().SingleAsync();
        Assert.Equal("ERPWEB", job.SourceSystem);
        Assert.Equal("CALLCENTER", job.Channel);
        Assert.Equal(((short?)1, (int?)20430004, "alb_albaran_a4_nuevo"), (job.CodEmp, job.NumDocumento, job.Papel));
    }

    [Fact]
    public void En_la_impresora_el_trabajo_se_llama_por_su_documento()
    {
        Assert.Equal("A 20430004", IIppConfirmationService.JobNameFor("A", "1-A-20430004-alb_albaran_a4_nuevo", 20430004));
        Assert.Equal("A PRUEBA-X-001", IIppConfirmationService.JobNameFor("A", "PRUEBA-X-001"));
    }

    private async Task<int> CrearImpresoraAsync()
    {
        var res = await Client.PostAsJsonAsync("/api/printers", new
        {
            printerName = $"P-{Guid.NewGuid():N}"[..12], spoolQueue = $"\\\\srv\\q{Guid.NewGuid():N}"[..20], storeId = 1, isActive = true
        });
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<ImpresoraDto>())!.PrinterId;
    }

    private sealed record ValorDto(string Code, string Name, bool IsActive);
    private sealed record CatalogoDto(List<ValorDto> DocumentTypes, List<ValorDto> Channels, List<ValorDto> SourceSystems);
    private sealed record ReglaDto(int RuleId, string? DocumentType, string? Channel);
    private sealed record ImpresoraDto(int PrinterId);
}
