namespace ImpresorasService.Infrastructure.Persistence;

public class SourcePrintJobRecord
{
    public long Id { get; set; }
    public string SourceSystem { get; set; } = string.Empty;
    public string ExternalJobId { get; set; } = string.Empty;
    public int StoreId { get; set; }
    public string DocumentType { get; set; } = string.Empty;
    public string? Channel { get; set; }
    // El documento del ERP (ERP_SERCA docs/impresion/c_88, D-88.4); null en las pruebas.
    public short? CodEmp { get; set; }
    public int? NumDocumento { get; set; }
    public string? Papel { get; set; }
    // Impresora fija (listados del generador, ERP_SERCA c_88 D-88.22): sin reglas. Null: por reglas.
    public int? PrinterId { get; set; }
    /// <summary>
    /// Nullable desde que existe la retencion: una vez procesada la fila, el barrido libera el
    /// blob y conserva el resto. Las filas sin procesar SIEMPRE lo tienen — la ingesta no las
    /// toca antes de acusarlas.
    /// </summary>
    public byte[]? PdfBlob { get; set; } = Array.Empty<byte>();

    /// <summary>Alternativa a PdfBlob: URL de la que la ingesta descarga el PDF (solo hosts de Source:PdfUrlHosts).</summary>
    public string? PdfUrl { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public bool IsProcessed { get; set; }

    /// <summary>Worker que reclamó la fila para ingesta (arrendamiento/concurrencia).</summary>
    public string? ClaimedBy { get; set; }

    /// <summary>Caducidad del arrendamiento; otra instancia puede reclamar si expira.</summary>
    public DateTimeOffset? ClaimedUntilUtc { get; set; }

    /// <summary>Token único por lote de fetch para localizar filas reclamadas en esta operación.</summary>
    public string? ClaimToken { get; set; }
}
