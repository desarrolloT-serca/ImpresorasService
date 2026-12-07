using ImpresorasService.Domain;

namespace ImpresorasService.Domain.Entities;

public class PrintJob
{
    public Guid JobId { get; set; }
    public string SourceSystem { get; set; } = string.Empty;
    public string ExternalJobId { get; set; } = string.Empty;
    public int StoreId { get; set; }
    public string DocumentType { get; set; } = string.Empty;
    public string Channel { get; set; } = Catalogos.CanalPorDefecto;
    // El documento del ERP (ERP_SERCA docs/impresion/c_88, D-88.4): empresa, número (num_alb, num_presu,
    // num_abo o num_traspaso) y papel (el informe del generador). Null en las pruebas.
    public short? CodEmp { get; set; }
    public int? NumDocumento { get; set; }
    public string? Papel { get; set; }
    public byte[]? PdfBlob { get; set; }
    public string PdfSha256 { get; set; } = string.Empty;
    public PrintJobStatus Status { get; set; } = PrintJobStatus.Pending;
    public int? PrinterId { get; set; }
    // Número que dio la impresora al imprimir por IP (IPP): con él se confirma ese trabajo concreto.
    public int? IppJobId { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? NextRetryAtUtc { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LastErrorMessage { get; set; }
    public Guid CorrelationId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    // Última vez que se volvió a mandar (reintento o reimpresión); null si nunca. La cola ordena
    // por ella o, si no hay, por la llegada: lo reimpreso sube arriba aunque aún no haya salido.
    public DateTimeOffset? LastRequeuedAtUtc { get; set; }
    // Si se desvió a la reserva (ERP_SERCA docs/75), la impresora de la que vino; el detalle, en el
    // evento DIVERTED. Null si nunca se desvió.
    public int? DivertedFromPrinterId { get; set; }
    // Impresora fija que pidió el origen (ERP_SERCA c_88, D-88.22): el enrutado, el reintento y la
    // reimpresión van a ella sin mirar las reglas. Null: por reglas, como siempre.
    public int? TargetPrinterId { get; set; }
}
