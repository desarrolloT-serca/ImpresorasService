using System.Globalization;
using ImpresorasService.Domain;
using ImpresorasService.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging;

namespace ImpresorasService.Infrastructure.Persistence;

public class ImpresorasDbContext : DbContext
{
    // Ventana de la heurística de duplicados (A-ARCH-05, G4.3): mismo JobId+OldStatus+NewStatus en
    // menos de esto es indicio de doble procesamiento concurrente (2 Workers sin lock, ver G4.1).
    // ponytail: heurística por tiempo, no una unicidad real — un reintento legítimo muy rápido
    // (backoff corto) podría dar un falso positivo; subir el umbral si eso genera ruido.
    private static readonly TimeSpan DuplicateEventDetectionWindow = TimeSpan.FromSeconds(5);
    // Fechas. En PostgreSQL son timestamptz nativos; Npgsql solo acepta DateTimeOffset con offset 0,
    // así que se normaliza a UTC al escribir (una fecha con +02:00 de la Api llegaría tal cual).
    private static readonly ValueConverter<DateTimeOffset, DateTimeOffset> ToUtcConverter =
        new(toDb => toDb.ToUniversalTime(), fromDb => fromDb);

    private static readonly ValueConverter<DateTimeOffset?, DateTimeOffset?> NullableToUtcConverter =
        new(toDb => toDb.HasValue ? toDb.Value.ToUniversalTime() : null, fromDb => fromDb);

    // Los tests usan SQLite, que no compara ni ordena DateTimeOffset en SQL: ahí se guardan como texto
    // ISO de ancho fijo en UTC, que ordena y compara igual. Solo para SQLite (ver ProviderModelCacheKey).
    private const string SqliteDateFormat = "yyyy-MM-dd HH:mm:ss";

    private static readonly ValueConverter<DateTimeOffset, string> DateTimeOffsetToStringConverter =
        new(
            toDb => toDb.UtcDateTime.ToString(SqliteDateFormat, CultureInfo.InvariantCulture),
            fromDb => ParseSqliteDate(fromDb));

    private static readonly ValueConverter<DateTimeOffset?, string?> NullableDateTimeOffsetToStringConverter =
        new(
            toDb => toDb.HasValue
                ? toDb.Value.UtcDateTime.ToString(SqliteDateFormat, CultureInfo.InvariantCulture)
                : null,
            fromDb => string.IsNullOrWhiteSpace(fromDb) ? null : ParseSqliteDate(fromDb));

    private static readonly ValueConverter<Guid, byte[]> GuidToBytesConverter =
        new(
            toDb => toDb.ToByteArray(),
            fromDb => new Guid(fromDb));

    private static readonly ValueConverter<Guid?, byte[]?> NullableGuidToBytesConverter =
        new(
            toDb => toDb.HasValue ? toDb.Value.ToByteArray() : null,
            fromDb => fromDb == null ? (Guid?)null : new Guid(fromDb));

    private readonly ILogger<ImpresorasDbContext>? _logger;

    public ImpresorasDbContext(DbContextOptions<ImpresorasDbContext> options, ILogger<ImpresorasDbContext>? logger = null) : base(options)
    {
        _logger = logger;
    }

    private static DateTimeOffset ParseSqliteDate(string value) =>
        DateTimeOffset.ParseExact(value.Trim(), SqliteDateFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    // El modelo depende del proveedor (fechas nativas o texto). EF cachea un modelo por tipo de
    // contexto; sin esto, un proceso que use los dos (los tests) reutilizaría el del primero.
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.ReplaceService<IModelCacheKeyFactory, ProviderModelCacheKey>();

    private sealed class ProviderModelCacheKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), context.Database.ProviderName, designTime);
    }

    public override int SaveChanges()
    {
        DetectDuplicatePrintJobEvents();
        return base.SaveChanges();
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await DetectDuplicatePrintJobEventsAsync(cancellationToken);
        return await base.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Log de warning (A-ARCH-05, G4.3) si un PrintJobEvent nuevo repite JobId+OldStatus+NewStatus
    /// de uno ya persistido en <see cref="DuplicateEventDetectionWindow"/> — indicio de doble
    /// procesamiento concurrente. No bloquea el insert, solo observa (G4.1 ya evita la causa raíz).
    /// </summary>
    private void DetectDuplicatePrintJobEvents()
    {
        foreach (var e in NewPrintJobEventsPendingCheck())
        {
            var (lowerBound, upperBound) = DuplicateWindowFor(e);
            try
            {
                var duplicateExists = PrintJobEvents.Any(x =>
                    x.JobId == e.JobId && x.NewStatus == e.NewStatus && x.OldStatus == e.OldStatus
                    && x.OccurredAtUtc >= lowerBound && x.OccurredAtUtc <= upperBound);

                if (duplicateExists)
                    LogDuplicateEvent(e);
            }
            catch (Exception ex)
            {
                // Heurística de observabilidad: un fallo aquí nunca debe bloquear el guardado real.
                _logger?.LogWarning(ex, "No se pudo comprobar duplicados de PrintJobEvent para jobId={JobId}.", e.JobId);
            }
        }
    }

    private async Task DetectDuplicatePrintJobEventsAsync(CancellationToken cancellationToken)
    {
        foreach (var e in NewPrintJobEventsPendingCheck())
        {
            var (lowerBound, upperBound) = DuplicateWindowFor(e);
            try
            {
                var duplicateExists = await PrintJobEvents.AnyAsync(x =>
                    x.JobId == e.JobId && x.NewStatus == e.NewStatus && x.OldStatus == e.OldStatus
                    && x.OccurredAtUtc >= lowerBound && x.OccurredAtUtc <= upperBound,
                    cancellationToken);

                if (duplicateExists)
                    LogDuplicateEvent(e);
            }
            catch (Exception ex)
            {
                // Heurística de observabilidad: un fallo aquí nunca debe bloquear el guardado real.
                _logger?.LogWarning(ex, "No se pudo comprobar duplicados de PrintJobEvent para jobId={JobId}.", e.JobId);
            }
        }
    }

    private IEnumerable<PrintJobEvent> NewPrintJobEventsPendingCheck() => ChangeTracker.Entries<PrintJobEvent>()
        .Where(entry => entry.State == EntityState.Added)
        .Select(entry => entry.Entity);

    private static (DateTimeOffset lower, DateTimeOffset upper) DuplicateWindowFor(PrintJobEvent e) =>
        (e.OccurredAtUtc - DuplicateEventDetectionWindow, e.OccurredAtUtc + DuplicateEventDetectionWindow);

    private void LogDuplicateEvent(PrintJobEvent e) => _logger?.LogWarning(
        "Posible evento duplicado de PrintJobEvent: mismo JobId+OldStatus+NewStatus en menos de {WindowSeconds}s. " +
        "jobId={JobId} oldStatus={OldStatus} newStatus={NewStatus} occurredAtUtc={OccurredAtUtc}.",
        DuplicateEventDetectionWindow.TotalSeconds, e.JobId, e.OldStatus, e.NewStatus, e.OccurredAtUtc);

    public DbSet<PrintJob> PrintJobs => Set<PrintJob>();
    public DbSet<PrintJobEvent> PrintJobEvents => Set<PrintJobEvent>();
    public DbSet<SourcePrintJobRecord> SourcePrintJobs => Set<SourcePrintJobRecord>();
    public DbSet<Printer> Printers => Set<Printer>();
    public DbSet<PageCounterReading> PageCounterReadings => Set<PageCounterReading>();
    public DbSet<RoutingRule> RoutingRules => Set<RoutingRule>();
    public DbSet<Store> Stores => Set<Store>();
    public DbSet<DashboardThreshold> DashboardThresholds => Set<DashboardThreshold>();
    public DbSet<TelegramConfig> TelegramConfigs => Set<TelegramConfig>();
    public DbSet<TelegramChat> TelegramChats => Set<TelegramChat>();
    public DbSet<StoreAlertState> StoreAlertStates => Set<StoreAlertState>();
    public DbSet<WorkerLock> WorkerLocks => Set<WorkerLock>();
    public DbSet<DocumentTypeEntry> DocumentTypes => Set<DocumentTypeEntry>();
    public DbSet<ChannelEntry> Channels => Set<ChannelEntry>();
    public DbSet<SourceSystemEntry> SourceSystems => Set<SourceSystemEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PrintJob>(entity =>
        {
            entity.ToTable("printer_print_job");
            entity.HasKey(x => x.JobId);
            entity.Property(x => x.JobId).HasColumnName("job_id");
            entity.Property(x => x.JobId).HasConversion(GuidToBytesConverter);
            entity.Property(x => x.SourceSystem).HasColumnName("source_system");
            entity.Property(x => x.ExternalJobId).HasColumnName("external_job_id");
            entity.Property(x => x.StoreId).HasColumnName("store_id");
            entity.Property(x => x.DocumentType).HasColumnName("document_type");
            entity.Property(x => x.Channel).HasColumnName("channel");
            entity.Property(x => x.PdfBlob).HasColumnName("pdf_blob");
            entity.Property(x => x.PdfSha256).HasColumnName("pdf_sha256");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.PrinterId).HasColumnName("printer_id");
            entity.Property(x => x.IppJobId).HasColumnName("ipp_job_id");
            entity.Property(x => x.AttemptCount).HasColumnName("attempt_count");
            entity.Property(x => x.NextRetryAtUtc).HasColumnName("next_retry_at_utc");
            entity.Property(x => x.LastErrorCode).HasColumnName("last_error_code");
            entity.Property(x => x.LastErrorMessage).HasColumnName("last_error_message");
            entity.Property(x => x.CorrelationId).HasColumnName("correlation_id");
            entity.Property(x => x.CorrelationId).HasConversion(GuidToBytesConverter);
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
            entity.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc");
            entity.Property(x => x.LastRequeuedAtUtc).HasColumnName("last_requeued_at_utc");
            entity.Property(x => x.DivertedFromPrinterId).HasColumnName("diverted_from_printer_id");
            entity.Property(x => x.TargetPrinterId).HasColumnName("target_printer_id");
            entity.Property(x => x.CodEmp).HasColumnName("cod_emp");
            entity.Property(x => x.NumDocumento).HasColumnName("num_documento");
            entity.Property(x => x.Papel).HasColumnName("papel").HasMaxLength(80);
            // Sin token de concurrencia a propósito: la exclusión entre procesos la da el estado en el
            // WHERE del UPDATE (PrintExecutionService.TryTransitionAsync).
            entity.Property(x => x.SourceSystem).HasMaxLength(50).IsRequired();
            entity.Property(x => x.ExternalJobId).HasMaxLength(120).IsRequired();
            entity.Property(x => x.DocumentType).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Channel).HasMaxLength(40).HasDefaultValue(Catalogos.CanalPorDefecto);
            entity.Property(x => x.PdfSha256).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
            entity.Property(x => x.PrinterId);
            entity.Property(x => x.LastErrorCode).HasMaxLength(60);
            entity.Property(x => x.LastErrorMessage).HasMaxLength(1000);
            entity.HasIndex(x => new { x.SourceSystem, x.ExternalJobId }).IsUnique();
            // Un trabajo por papel y documento (D-88.4), como ix_printer_print_job_documento de la base.
            entity.HasIndex(x => new { x.CodEmp, x.DocumentType, x.NumDocumento, x.Papel }).IsUnique()
                .HasFilter("num_documento IS NOT NULL").HasDatabaseName("ix_printer_print_job_documento");
            entity.HasIndex(x => new { x.Status, x.NextRetryAtUtc });
        });

        modelBuilder.Entity<PrintJobEvent>(entity =>
        {
            entity.ToTable("printer_print_job_event");
            entity.HasKey(x => x.EventId);
            entity.Property(x => x.EventId).HasColumnName("event_id");
            entity.Property(x => x.JobId).HasColumnName("job_id");
            entity.Property(x => x.JobId).HasConversion(GuidToBytesConverter);
            entity.Property(x => x.EventType).HasColumnName("event_type");
            entity.Property(x => x.OldStatus).HasColumnName("old_status");
            entity.Property(x => x.NewStatus).HasColumnName("new_status");
            entity.Property(x => x.ErrorCode).HasColumnName("error_code");
            entity.Property(x => x.Message).HasColumnName("message");
            entity.Property(x => x.ActorType).HasColumnName("actor_type");
            entity.Property(x => x.ActorId).HasColumnName("actor_id");
            entity.Property(x => x.MetadataJson).HasColumnName("metadata_json");
            entity.Property(x => x.OccurredAtUtc).HasColumnName("occurred_at_utc");
            entity.Property(x => x.EventType).HasMaxLength(60).IsRequired();
            entity.Property(x => x.OldStatus).HasConversion<string>().HasMaxLength(40);
            entity.Property(x => x.NewStatus).HasConversion<string>().HasMaxLength(40);
            entity.Property(x => x.ErrorCode).HasMaxLength(60);
            entity.Property(x => x.Message).HasMaxLength(1000);
            entity.Property(x => x.ActorType).HasMaxLength(30).IsRequired();
            entity.Property(x => x.ActorId).HasMaxLength(120);

            entity.HasIndex(x => new { x.JobId, x.OccurredAtUtc });
            // KPI y registro de reimpresiones: solo las filas REPRINT.
            entity.HasIndex(x => x.OccurredAtUtc).HasFilter("event_type = 'REPRINT'")
                .HasDatabaseName("ix_printer_print_job_event_reprint");
        });

        modelBuilder.Entity<SourcePrintJobRecord>(entity =>
        {
            entity.ToTable("printer_source_print_job");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SourceSystem).HasColumnName("source_system");
            entity.Property(x => x.ExternalJobId).HasColumnName("external_job_id");
            entity.Property(x => x.StoreId).HasColumnName("store_id");
            entity.Property(x => x.DocumentType).HasColumnName("document_type");
            entity.Property(x => x.Channel).HasColumnName("channel");
            entity.Property(x => x.PdfBlob).HasColumnName("pdf_blob");
            entity.Property(x => x.PdfUrl).HasColumnName("pdf_url");
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
            entity.Property(x => x.IsProcessed).HasColumnName("is_processed");
            entity.Property(x => x.ClaimedBy).HasColumnName("claimed_by");
            entity.Property(x => x.ClaimedUntilUtc).HasColumnName("claimed_until_utc");
            entity.Property(x => x.ClaimToken).HasColumnName("claim_token");
            entity.Property(x => x.CodEmp).HasColumnName("cod_emp");
            entity.Property(x => x.NumDocumento).HasColumnName("num_documento");
            entity.Property(x => x.Papel).HasColumnName("papel").HasMaxLength(80);
            entity.Property(x => x.PrinterId).HasColumnName("printer_id");
            entity.Property(x => x.SourceSystem).HasMaxLength(50).IsRequired();
            entity.Property(x => x.ExternalJobId).HasMaxLength(120).IsRequired();
            entity.Property(x => x.DocumentType).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Channel).HasMaxLength(40);
            // Sin IsRequired: la retencion pone el blob a NULL en las filas ya procesadas
            // (PdfRetention.ReleaseExpiredSourcePdfsAsync).
            entity.Property(x => x.CreatedAtUtc).IsRequired();
            entity.Property(x => x.IsProcessed).HasDefaultValue(false);
            entity.Property(x => x.ClaimedBy).HasMaxLength(200);
            entity.Property(x => x.ClaimToken).HasMaxLength(64);

            entity.HasIndex(x => new { x.IsProcessed, x.CreatedAtUtc });
            entity.HasIndex(x => new { x.IsProcessed, x.ClaimedUntilUtc, x.Id });
        });

        modelBuilder.Entity<Printer>(entity =>
        {
            entity.ToTable("printer_printer");
            entity.HasKey(x => x.PrinterId);
            entity.Property(x => x.PrinterId).HasColumnName("printer_id");
            entity.Property(x => x.PrinterName).HasColumnName("printer_name");
            entity.Property(x => x.SpoolQueue).HasColumnName("spool_queue");
            entity.Property(x => x.Host).HasColumnName("host");
            entity.Property(x => x.StoreId).HasColumnName("store_id");
            entity.Property(x => x.IsActive).HasColumnName("is_active");
            entity.Property(x => x.CapabilitiesJson).HasColumnName("capabilities_json");
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
            entity.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc");
            entity.Property(x => x.ConnectionFailuresStreak).HasColumnName("connection_failures_streak");
            entity.Property(x => x.LastConnectionOk).HasColumnName("last_connection_ok");
            entity.Property(x => x.LastConnectionCheckAtUtc).HasColumnName("last_connection_check_at_utc");
            entity.Property(x => x.LastConnectionTransport).HasColumnName("last_connection_transport");
            entity.Property(x => x.LastConnectionError).HasColumnName("last_connection_error");
            entity.Property(x => x.ConnectionFailingSinceUtc).HasColumnName("connection_failing_since_utc");
            entity.Property(x => x.PrinterId).ValueGeneratedOnAdd();
            entity.Property(x => x.PrinterName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.SpoolQueue).HasMaxLength(200);
            entity.Property(x => x.Host).HasMaxLength(255);
            entity.Property(x => x.StoreId).IsRequired();
            entity.Property(x => x.IsActive).HasDefaultValue(true);
            entity.Property(x => x.CapabilitiesJson);
            entity.Property(x => x.ConnectionFailuresStreak).HasDefaultValue(0);
            entity.Property(x => x.LastConnectionOk);
            entity.Property(x => x.LastConnectionCheckAtUtc);
            entity.Property(x => x.LastConnectionTransport).HasMaxLength(40);
            entity.Property(x => x.LastConnectionError).HasMaxLength(400);
            entity.Property(x => x.IppSupported).HasColumnName("ipp_supported");
            entity.Property(x => x.IppState).HasColumnName("ipp_state");
            entity.Property(x => x.IppStateReasons).HasColumnName("ipp_state_reasons").HasMaxLength(400);
            entity.Property(x => x.IppStateMessage).HasColumnName("ipp_state_message").HasMaxLength(400);
            entity.Property(x => x.IppQueuedJobs).HasColumnName("ipp_queued_jobs");
            entity.Property(x => x.IppMarkersJson).HasColumnName("ipp_markers_json");
            entity.Property(x => x.IppMakeAndModel).HasColumnName("ipp_make_and_model").HasMaxLength(200);
            entity.Property(x => x.IppMoreInfoUrl).HasColumnName("ipp_more_info_url").HasMaxLength(400);
            entity.Property(x => x.IppCheckedAtUtc).HasColumnName("ipp_checked_at_utc");
            entity.Property(x => x.IppStateSinceUtc).HasColumnName("ipp_state_since_utc");
            entity.Property(x => x.IppFirmware).HasColumnName("ipp_firmware").HasMaxLength(200);
            entity.Property(x => x.IppUpSinceUtc).HasColumnName("ipp_up_since_utc");
            entity.Property(x => x.IppTraysJson).HasColumnName("ipp_trays_json");
            entity.Property(x => x.BackupPrinterId).HasColumnName("backup_printer_id");
            // Como en la base (migración 2026-11-11-desvio-reserva.sql): borrar la reserva la deja sin.
            entity.HasOne<Printer>().WithMany().HasForeignKey(x => x.BackupPrinterId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.ToTable(t => t.HasCheckConstraint(
                "ck_printer_printer_backup_no_self", "backup_printer_id <> printer_id"));

            entity.HasIndex(x => new { x.StoreId, x.SpoolQueue }).IsUnique();
        });

        modelBuilder.Entity<PageCounterReading>(entity =>
        {
            entity.ToTable("printer_page_counter");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(x => x.PrinterId).HasColumnName("printer_id");
            entity.Property(x => x.BusinessDay).HasColumnName("business_day");
            entity.Property(x => x.TotalPages).HasColumnName("total_pages");
            entity.Property(x => x.Source).HasColumnName("source").HasMaxLength(20).IsRequired();
            entity.Property(x => x.ReadAtUtc).HasColumnName("read_at_utc");
            entity.Property(x => x.TonerDaysLeft).HasColumnName("toner_days_left");
            entity.HasIndex(x => new { x.PrinterId, x.BusinessDay }).IsUnique();
        });

        modelBuilder.Entity<RoutingRule>(entity =>
        {
            entity.ToTable("printer_routing_rule");
            entity.HasKey(x => x.RuleId);
            entity.Property(x => x.RuleId).HasColumnName("rule_id");
            entity.Property(x => x.Priority).HasColumnName("priority");
            entity.Property(x => x.StoreId).HasColumnName("store_id");
            entity.Property(x => x.DocumentType).HasColumnName("document_type");
            entity.Property(x => x.Channel).HasColumnName("channel");
            entity.Property(x => x.PrinterId).HasColumnName("printer_id");
            entity.Property(x => x.IsActive).HasColumnName("is_active");
            entity.Property(x => x.ValidFromUtc).HasColumnName("valid_from_utc");
            entity.Property(x => x.ValidToUtc).HasColumnName("valid_to_utc");
            entity.Property(x => x.CreatedBy).HasColumnName("created_by");
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
            entity.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc");
            entity.Property(x => x.RuleId).ValueGeneratedOnAdd();
            entity.Property(x => x.DocumentType).HasMaxLength(80);
            entity.Property(x => x.Channel).HasMaxLength(40);
            entity.Property(x => x.CreatedBy).HasMaxLength(120).IsRequired();
            entity.Property(x => x.IsActive).HasDefaultValue(true);

            entity.HasOne(x => x.Printer)
                .WithMany()
                .HasForeignKey(x => x.PrinterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new { x.IsActive, x.Priority, x.StoreId, x.DocumentType, x.Channel });
        });

        // Catálogos (migración 2026-11-30-tipos-canales.sql). Los valores, sembrados también aquí: en
        // PostgreSQL no se usa (el esquema no sale del modelo); en las pruebas, EnsureCreated los crea.
        modelBuilder.Entity<DocumentTypeEntry>(entity =>
        {
            entity.ToTable("printer_document_type");
            entity.HasKey(x => x.Code);
            entity.Property(x => x.Code).HasColumnName("code").HasMaxLength(10);
            entity.Property(x => x.Name).HasColumnName("name").HasMaxLength(60).IsRequired();
            entity.Property(x => x.IsActive).HasColumnName("is_active");
            entity.HasData(Catalogos.TiposDocumento);
        });
        modelBuilder.Entity<ChannelEntry>(entity =>
        {
            entity.ToTable("printer_channel");
            entity.HasKey(x => x.Code);
            entity.Property(x => x.Code).HasColumnName("code").HasMaxLength(40);
            entity.Property(x => x.Name).HasColumnName("name").HasMaxLength(60).IsRequired();
            entity.Property(x => x.IsActive).HasColumnName("is_active");
            entity.HasData(Catalogos.Canales);
        });
        modelBuilder.Entity<SourceSystemEntry>(entity =>
        {
            entity.ToTable("printer_source_system");
            entity.HasKey(x => x.Code);
            entity.Property(x => x.Code).HasColumnName("code").HasMaxLength(50);
            entity.Property(x => x.Name).HasColumnName("name").HasMaxLength(60).IsRequired();
            entity.Property(x => x.IsActive).HasColumnName("is_active");
            entity.HasData(Catalogos.Origenes);
        });

        // En PostgreSQL printer_store es una vista sobre gesserca.fdalmacen (crear-esquema.sql). ToTable y no
        // ToView a propósito: así EnsureCreated la crea como tabla en las pruebas (SQLite) y se puede sembrar.
        modelBuilder.Entity<Store>(entity =>
        {
            entity.ToTable("printer_store");
            entity.HasKey(x => x.StoreId);
            entity.Property(x => x.StoreId).HasColumnName("store_id");
            entity.Property(x => x.Name).HasColumnName("name");
            entity.Property(x => x.IsActive).HasColumnName("is_active");
            entity.Property(x => x.StoreId).ValueGeneratedNever();
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
        });

        modelBuilder.Entity<DashboardThreshold>(entity =>
        {
            entity.ToTable("printer_dashboard_threshold");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.WarningQueueMin).HasColumnName("warning_queue_min");
            entity.Property(x => x.CriticalQueueMin).HasColumnName("critical_queue_min");
            entity.Property(x => x.QueueWarningSeverity).HasColumnName("queue_warning_severity");
            entity.Property(x => x.QueueCriticalSeverity).HasColumnName("queue_critical_severity");
            entity.Property(x => x.WarningFailedWithoutRetryMin).HasColumnName("warning_failed_without_retry_min");
            entity.Property(x => x.CriticalFailedWithoutRetryMin).HasColumnName("critical_failed_without_retry_min");
            entity.Property(x => x.FailedWarningSeverity).HasColumnName("failed_warning_severity");
            entity.Property(x => x.FailedCriticalSeverity).HasColumnName("failed_critical_severity");
            entity.Property(x => x.MissingHostMin).HasColumnName("missing_host_min");
            entity.Property(x => x.MissingHostSeverity).HasColumnName("missing_host_severity");
            entity.Property(x => x.ConnWarningFailuresMin).HasColumnName("conn_warning_failures_min");
            entity.Property(x => x.ConnCriticalFailuresMin).HasColumnName("conn_critical_failures_min");
            entity.Property(x => x.ConnWarningSeverity).HasColumnName("conn_warning_severity");
            entity.Property(x => x.ConnCriticalSeverity).HasColumnName("conn_critical_severity");
            entity.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc");
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.WarningQueueMin).HasDefaultValue(10);
            entity.Property(x => x.CriticalQueueMin).HasDefaultValue(30);
            entity.Property(x => x.QueueWarningSeverity).HasMaxLength(20).HasDefaultValue("warning").IsRequired();
            entity.Property(x => x.QueueCriticalSeverity).HasMaxLength(20).HasDefaultValue("critical").IsRequired();
            entity.Property(x => x.WarningFailedWithoutRetryMin).HasDefaultValue(1);
            entity.Property(x => x.CriticalFailedWithoutRetryMin).HasDefaultValue(5);
            entity.Property(x => x.FailedWarningSeverity).HasMaxLength(20).HasDefaultValue("warning").IsRequired();
            entity.Property(x => x.FailedCriticalSeverity).HasMaxLength(20).HasDefaultValue("critical").IsRequired();
            entity.Property(x => x.MissingHostMin).HasDefaultValue(1);
            entity.Property(x => x.MissingHostSeverity).HasMaxLength(20).HasDefaultValue("warning").IsRequired();
            entity.Property(x => x.ConnWarningFailuresMin).HasDefaultValue(2);
            entity.Property(x => x.ConnCriticalFailuresMin).HasDefaultValue(3);
            entity.Property(x => x.ConnWarningSeverity).HasMaxLength(20).HasDefaultValue("warning").IsRequired();
            entity.Property(x => x.ConnCriticalSeverity).HasMaxLength(20).HasDefaultValue("critical").IsRequired();
            entity.Property(x => x.UpdatedAtUtc).IsRequired();
        });

        modelBuilder.Entity<TelegramConfig>(entity =>
        {
            entity.ToTable("printer_telegram_config");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(x => x.MinSeverity).HasColumnName("min_severity").HasMaxLength(20).HasDefaultValue("critical").IsRequired();
            entity.Property(x => x.NotifyOnRecovery).HasColumnName("notify_on_recovery").HasDefaultValue(true).IsRequired();
            entity.Property(x => x.CheckIntervalMinutes).HasColumnName("check_interval_minutes").HasDefaultValue(5).IsRequired();
            entity.Property(x => x.BotToken).HasColumnName("bot_token").HasMaxLength(100);
            entity.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc").IsRequired();
        });

        modelBuilder.Entity<TelegramChat>(entity =>
        {
            entity.ToTable("printer_telegram_chat");
            entity.HasKey(x => x.ChatId);
            entity.Property(x => x.ChatId).HasColumnName("chat_id").ValueGeneratedNever();
            entity.Property(x => x.Description).HasColumnName("description").HasMaxLength(120);
            entity.Property(x => x.IsActive).HasColumnName("is_active").HasDefaultValue(true).IsRequired();
            entity.Property(x => x.StoreId).HasColumnName("store_id");
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc").IsRequired();
        });

        modelBuilder.Entity<StoreAlertState>(entity =>
        {
            entity.ToTable("printer_alert_state");
            entity.HasKey(x => x.StoreId);
            entity.Property(x => x.StoreId).HasColumnName("store_id").ValueGeneratedNever();
            entity.Property(x => x.LastHealth).HasColumnName("last_health").HasMaxLength(20).HasDefaultValue("healthy").IsRequired();
            entity.Property(x => x.NotifiedHealth).HasColumnName("notified_health").HasMaxLength(20);
            entity.Property(x => x.NotifiedAtUtc).HasColumnName("notified_at_utc");
            entity.Property(x => x.CheckedAtUtc).HasColumnName("checked_at_utc").IsRequired();
        });

        modelBuilder.Entity<WorkerLock>(entity =>
        {
            entity.ToTable("printer_worker_lock");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(x => x.Holder).HasColumnName("holder").HasMaxLength(200);
            entity.Property(x => x.HeartbeatAtUtc).HasColumnName("heartbeat_utc").IsRequired();
        });

        var nativeDates = Database.IsNpgsql();
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTimeOffset))
                    property.SetValueConverter(nativeDates ? ToUtcConverter : DateTimeOffsetToStringConverter);
                else if (property.ClrType == typeof(DateTimeOffset?))
                    property.SetValueConverter(nativeDates ? NullableToUtcConverter : NullableDateTimeOffsetToStringConverter);
                else if (property.ClrType == typeof(Guid))
                    property.SetValueConverter(GuidToBytesConverter);
                else if (property.ClrType == typeof(Guid?))
                    property.SetValueConverter(NullableGuidToBytesConverter);
            }
        }
    }
}
