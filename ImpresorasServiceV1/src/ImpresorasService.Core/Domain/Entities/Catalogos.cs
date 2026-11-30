namespace ImpresorasService.Domain.Entities;

// Valores cerrados de tipo de documento, canal y origen (ERP_SERCA docs/impresion/c_88, D-88.17): la base los
// exige con claves ajenas y la web toma de aquí los nombres. Son de prueba: se cambian editando filas.
// ponytail: tres clases iguales en vez de una jerarquía; EF mapea cada una a su tabla sin más.

public sealed class DocumentTypeEntry
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
}

public sealed class ChannelEntry
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
}

public sealed class SourceSystemEntry
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
}

public static class Catalogos
{
    /// <summary>Canal de un trabajo sin canal (D-88.15).</summary>
    public const string CanalPorDefecto = "GENERAL";

    /// <summary>Origen de los trabajos de la pantalla de Pruebas del ERP.</summary>
    public const string OrigenPruebas = "PRUEBA";

    // Los mismos que siembra la migración 2026-11-30-tipos-canales.sql (y crear-esquema.sql). Aquí, para
    // que las pruebas (SQLite, EnsureCreated) tengan los catálogos sin sembrarlos a mano. Los inactivos son
    // los transitorios que aún escriben el ERP y el Worker anteriores (c_88 §10.5).
    public static readonly DocumentTypeEntry[] TiposDocumento =
    [
        new() { Code = "A", Name = "Albarán" },
        new() { Code = "P", Name = "Presupuesto" },
        new() { Code = "C", Name = "Contado" },
        new() { Code = "T", Name = "Traspaso" },
        new() { Code = "AB", Name = "Abono" },
    ];

    public static readonly ChannelEntry[] Canales =
    [
        new() { Code = "AD360", Name = "AD360" },
        new() { Code = "CALLCENTER", Name = "Call Center" },
        new() { Code = "CARROCERIA", Name = "Carrocería" },
        new() { Code = "TIENDA", Name = "Tienda" },
        new() { Code = CanalPorDefecto, Name = "General" },
        new() { Code = "DEFAULT", Name = "Sin canal (transitorio)", IsActive = false },
    ];

    public static readonly SourceSystemEntry[] Origenes =
    [
        new() { Code = "ERPWEB", Name = "ERP web" },
        new() { Code = "ERPPB", Name = "ERP antiguo" },
        new() { Code = "AD360", Name = "AD360" },
        new() { Code = OrigenPruebas, Name = "Pruebas" },
        new() { Code = "ERP", Name = "ERP (transitorio)", IsActive = false },
    ];

    /// <summary>Como compara el enrutador: sin espacios y en mayúsculas; null si viene vacío.</summary>
    public static string? Normalizar(string? valor) =>
        string.IsNullOrWhiteSpace(valor) ? null : valor.Trim().ToUpperInvariant();
}
