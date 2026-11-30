-- Marcha atras de 2026-11-30-tipos-canales.sql (ERP_SERCA docs/impresion/c_88; paso 39 de sql/03).
-- Antes, volver a la version del servicio y del ERP de antes del 30/11/2026 si ya se desplego la nueva.
-- Uso: node scripts/sql/migraciones/aplicar.mjs scripts/sql/migraciones/2026-11-30-tipos-canales-marcha-atras.sql
-- Deja las tablas como estaban salvo los trabajos de prueba borrados, que no vuelven (estan en la copia de
-- seguridad sacada antes de aplicar). Las reglas vuelven con sus valores de antes (copia, 27/11/2026).

ALTER TABLE printer_source_print_job DROP CONSTRAINT IF EXISTS fk_printer_source_print_job_document_type;
ALTER TABLE printer_source_print_job DROP CONSTRAINT IF EXISTS fk_printer_source_print_job_channel;
ALTER TABLE printer_source_print_job DROP CONSTRAINT IF EXISTS fk_printer_source_print_job_source_system;
ALTER TABLE printer_print_job DROP CONSTRAINT IF EXISTS fk_printer_print_job_document_type;
ALTER TABLE printer_print_job DROP CONSTRAINT IF EXISTS fk_printer_print_job_channel;
ALTER TABLE printer_print_job DROP CONSTRAINT IF EXISTS fk_printer_print_job_source_system;
ALTER TABLE printer_routing_rule DROP CONSTRAINT IF EXISTS fk_printer_routing_rule_document_type;
ALTER TABLE printer_routing_rule DROP CONSTRAINT IF EXISTS fk_printer_routing_rule_channel;
ALTER TABLE printer_print_job ALTER COLUMN channel SET DEFAULT 'DEFAULT';

DROP INDEX IF EXISTS ix_printer_print_job_documento;

ALTER TABLE printer_source_print_job DROP COLUMN IF EXISTS cod_emp, DROP COLUMN IF EXISTS num_documento,
    DROP COLUMN IF EXISTS papel;
ALTER TABLE printer_print_job DROP COLUMN IF EXISTS cod_emp, DROP COLUMN IF EXISTS num_documento,
    DROP COLUMN IF EXISTS papel;

DROP TABLE IF EXISTS printer_channel_department;
DROP TABLE IF EXISTS printer_document_type;
DROP TABLE IF EXISTS printer_channel;
DROP TABLE IF EXISTS printer_source_system;

-- Reglas: los valores de antes (copia, 27/11/2026).
UPDATE printer_routing_rule SET document_type = 'TRASPASOS' WHERE rule_id IN (3, 8) AND document_type = 'T';
UPDATE printer_routing_rule SET document_type = 'ALBARAN' WHERE rule_id = 4 AND document_type = 'A';
INSERT INTO printer_routing_rule (rule_id, priority, store_id, document_type, channel, printer_id, is_active,
    valid_from_utc, valid_to_utc, created_by, created_at_utc, updated_at_utc)
OVERRIDING SYSTEM VALUE
SELECT v.* FROM (VALUES
    (7, 0, 6, 'ALBARAN', 'WEB', 12, TRUE, timestamptz '2026-10-27 15:14:24.691+00', NULL::timestamptz, 'system',
     timestamptz '2026-10-27 15:14:24.691+00', timestamptz '2026-10-27 15:14:24.691+00'),
    (9, 0, 0, 'FACTURA', NULL::varchar, 25, TRUE, timestamptz '2026-11-11 11:26:38.346+00', NULL::timestamptz, 'system',
     timestamptz '2026-11-11 11:26:38.376+00', timestamptz '2026-11-11 11:26:38.376+00'))
    AS v(rule_id, priority, store_id, document_type, channel, printer_id, is_active,
         valid_from_utc, valid_to_utc, created_by, created_at_utc, updated_at_utc)
WHERE NOT EXISTS (SELECT 1 FROM printer_routing_rule r WHERE r.rule_id = v.rule_id);
