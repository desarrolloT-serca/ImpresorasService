namespace ImpresorasService.Infrastructure.Options;

public sealed class PrintExecutionOptions
{
    public const string SectionName = "PrintExecution";

    /// <summary>Intervalo de polling en segundos para jobs Routed.</summary>
    public int PollIntervalSeconds { get; set; } = 5;

    /// <summary>Tamaño del lote por ciclo.</summary>
    public int BatchSize { get; set; } = 10;

    /// <summary>
    /// Impresoras a las que se envía a la vez, cada una por su carril (ERP_SERCA docs/impresion/c_88
    /// §7): una impresora lenta o colgada no frena a las demás. 1 = de una en una, como antes.
    /// </summary>
    public int MaxImpresorasALaVez { get; set; } = 16;

    /// <summary>
    /// Plazo del envío por IP (Print-Job). El más lento medido tardó 5,3 s (c_88 §7): pasado esto, la
    /// impresora está colgada y se pausa en vez de retener su carril los 120 s de <c>TimeoutSeconds</c>.
    /// </summary>
    public int IppEnvioTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Cortacircuitos (c_88 §7): si la impresora no responde, sus trabajos esperan esto sin gastar
    /// intentos y luego uno vuelve a probar.
    /// </summary>
    public int PausaImpresoraSeconds { get; set; } = 60;

    /// <summary>Lo que espera un trabajo a una impresora que no responde antes de quedar en Error.</summary>
    public int MaxEsperaImpresoraMinutes { get; set; } = 60;

    /// <summary>Timeout por intento de impresión en segundos.</summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>Máximo número de intentos por job.</summary>
    public int MaxAttempts { get; set; } = 4;

    /// <summary>
    /// Espera antes de cada reintento. Solo se consumen <c>MaxAttempts - 1</c> valores: el último
    /// intento fallido va directo a <c>ErrorFinal</c> sin programar otra espera. Por eso con
    /// <c>MaxAttempts = 4</c> hay tres esperas, no cuatro — había un 90 aquí que no se usaba nunca.
    /// Los índices por encima del último se sujetan al último (ver <c>PrintExecutionService</c>), así
    /// que subir <c>MaxAttempts</c> sin alargar esta lista repite la última espera.
    /// </summary>
    public int[] BackoffSeconds { get; set; } = [15, 30, 60];

    /// <summary>
    /// Solo por IP (IPP), sin colas de Windows: para un servidor Linux o uno sin SumatraPDF. Vale en
    /// Production y en cualquier sistema; no se combina con <c>UseRealSpooler</c>.
    /// </summary>
    public bool SoloIp { get; set; }

    /// <summary>Ruta al ejecutable para imprimir PDF (ej. SumatraPDF). Si vacío, se intenta ubicación por defecto.</summary>
    public string? PdfPrinterExecutablePath { get; set; }

    /// <summary>
    /// Ajustes de impresión para SumatraPDF (por defecto "fit" para mejor compatibilidad).
    /// Ejemplos: fit, noscale, portrait, landscape.
    /// </summary>
    public string PrintSettings { get; set; } = "fit";

    /// <summary>Si true, no borra el PDF temporal cuando falla (para depurar en %TEMP%).</summary>
    public bool KeepTempFileOnFailure { get; set; }

    /// <summary>
    /// Ventana máxima permitida para un job en <c>SpoolAccepted</c>.
    /// Si supera este tiempo sin avanzar, se marca como <c>PrintedUnknown</c>.
    /// </summary>
    public int SpoolAcceptedMaxAgeSeconds { get; set; } = 120;

    /// <summary>Intervalo del watchdog (segundos) para jobs en <c>SpoolAccepted</c>.</summary>
    public int SpoolAcceptedWatchIntervalSeconds { get; set; } = 10;

    /// <summary>Tamaño de lote máximo por ciclo del watchdog.</summary>
    public int SpoolAcceptedWatchBatchSize { get; set; } = 50;

    /// <summary>
    /// Si true, el watchdog consulta IPP antes de marcar un job como <c>PrintedUnknown</c>.
    /// Requiere que la impresora sea accesible en el puerto 631.
    /// </summary>
    public bool IppConfirmationEnabled { get; set; } = true;

    /// <summary>Timeout en milisegundos para cada consulta IPP por impresora.</summary>
    public int IppTimeoutMs { get; set; } = 3000;
}
