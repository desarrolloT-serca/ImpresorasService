namespace ImpresorasService.Application.Models;

public sealed record IncomingPrintJob(
    long SourceJobId,
    string SourceSystem,
    string ExternalJobId,
    int StoreId,
    string DocumentType,
    string Channel,
    byte[] PdfBlob,
    DateTimeOffset CreatedAtUtc,
    // Motivo por el que pdf_url no sirve (y no servirá): el trabajo entra directo en ErrorFinal.
    string? PdfError = null,
    // pdf_url falló por la red y se sigue intentando: el trabajo entra a la vista, sin PDF y sin acuse.
    bool PdfRetrying = false,
    // El documento del ERP (ERP_SERCA docs/impresion/c_88, D-88.4); null en las pruebas.
    short? CodEmp = null,
    int? NumDocumento = null,
    string? Papel = null,
    // Impresora fija (D-88.22); null: por reglas.
    int? PrinterId = null
);
