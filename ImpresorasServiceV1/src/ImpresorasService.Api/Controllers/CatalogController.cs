using ImpresorasService.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ImpresorasService.Api.Controllers;

/// <summary>
/// Los valores cerrados de tipo de documento, canal y origen (ERP_SERCA docs/impresion/c_88, D-88.17), con
/// sus nombres, para las listas y las etiquetas de la web. Los inactivos son los transitorios: se devuelven
/// para poder poner nombre a lo que ya está en la cola, pero la web no los ofrece.
/// </summary>
[ApiController]
[Authorize(Policy = "EmployeeOrAbove")]
[Route("api/[controller]")]
public class CatalogController : ControllerBase
{
    private readonly ImpresorasDbContext _dbContext;

    public CatalogController(ImpresorasDbContext dbContext) => _dbContext = dbContext;

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken) => Ok(new
    {
        DocumentTypes = await _dbContext.DocumentTypes.AsNoTracking().OrderBy(x => x.Code)
            .Select(x => new { x.Code, x.Name, x.IsActive }).ToListAsync(cancellationToken),
        Channels = await _dbContext.Channels.AsNoTracking().OrderBy(x => x.Code)
            .Select(x => new { x.Code, x.Name, x.IsActive }).ToListAsync(cancellationToken),
        SourceSystems = await _dbContext.SourceSystems.AsNoTracking().OrderBy(x => x.Code)
            .Select(x => new { x.Code, x.Name, x.IsActive }).ToListAsync(cancellationToken),
    });
}
