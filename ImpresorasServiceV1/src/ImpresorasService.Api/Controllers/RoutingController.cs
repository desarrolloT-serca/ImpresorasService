using ImpresorasService.Application.Abstractions;
using ImpresorasService.Domain.Entities;
using ImpresorasService.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ImpresorasService.Api.Controllers;

[ApiController]
[Authorize(Policy = "AdminOnly")]
[Route("api/[controller]")]
public class RoutingController : ControllerBase
{
    private readonly IRoutingResolver _resolver;
    private readonly ImpresorasDbContext _db;

    public RoutingController(IRoutingResolver resolver, ImpresorasDbContext db)
    {
        _resolver = resolver;
        _db = db;
    }

    /// <summary>
    /// Resuelve la impresora para un trabajo según reglas activas.
    /// Orden: StoreId+DocumentType+Channel > StoreId+DocumentType > StoreId > Global.
    /// </summary>
    [HttpPost("resolve")]
    public async Task<IActionResult> Resolve([FromBody] ResolveRoutingRequest request, CancellationToken cancellationToken)
    {
        // La regla, no solo la impresora: el simulador de la pantalla de reglas marca cuál gana.
        var rule = await _resolver.ResolveRuleAsync(
            request.StoreId,
            request.DocumentType,
            request.Channel ?? Catalogos.CanalPorDefecto,
            cancellationToken);

        if (rule is null)
            return NotFound(new { error = "No hay regla aplicable para este trabajo.", code = "ROUTE_NOT_FOUND" });

        var printer = await _db.Printers
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.PrinterId == rule.PrinterId, cancellationToken);

        if (printer is null)
            return NotFound(new { error = "Impresora no encontrada." });

        return Ok(new { printerId = printer.PrinterId, ruleId = rule.RuleId, printer });
    }
}

public record ResolveRoutingRequest(int StoreId, string DocumentType, string? Channel = Catalogos.CanalPorDefecto);
