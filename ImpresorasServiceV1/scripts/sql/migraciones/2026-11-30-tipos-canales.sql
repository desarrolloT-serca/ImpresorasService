-- Migracion: tipos de documento, canales y origenes cerrados, e identificacion del documento en el trabajo
-- (ERP_SERCA docs/impresion/c_88, F1; decisiones D-88.1, D-88.2, D-88.4, D-88.15 a D-88.17; paso 39 de sql/03).
--
-- Que hace, en una transaccion (aplicar.mjs):
--   1. Catalogos: printer_document_type, printer_channel, printer_source_system y printer_channel_department
--      (departamento del operador -> canal). Valores de prueba (D-88.1): cambiarlos es editar filas.
--      Transitorios, mientras sigan desplegados el ERP y el Worker de antes del 30/11/2026: canal DEFAULT
--      (lo pone Pruebas) y origen ERP (con el que el Worker sobrescribe source_system). Van con is_active = false
--      para que no se ofrezcan en pantalla; se borran en la limpieza (c_88 §10.5, paso 4).
--   2. Columnas cod_emp, num_documento y papel en printer_source_print_job y printer_print_job (nullable).
--   3. Borra los trabajos de prueba (decision del 27/11/2026): sus eventos, la cola, la entrada y los eventos
--      huerfanos (sin trabajo). Aborta si alguno no es de prueba (external_job_id sin el prefijo PRUEBA-).
--   4. Reglas: TRASPASOS -> T, ALBARAN -> A; borra las de FACTURA (tipo que desaparece) y las de canal WEB
--      (canal que desaparece). Aborta si queda alguna con un tipo o canal fuera de los catalogos.
--   5. Claves ajenas de document_type, channel y source_system a los catalogos; canal por defecto GENERAL en la cola.
--   6. Indice unico del documento: (cod_emp, document_type, num_documento, papel) cuando hay numero.
--   7. Lectura de los catalogos para impresoras_service (el dueno, pb8_xp57, ya la tiene).
--
-- Uso, desde ImpresorasServiceV1:
--   node scripts/sql/migraciones/aplicar.mjs scripts/sql/migraciones/2026-11-30-tipos-canales.sql
-- Repetirla no cambia nada (todo con IF NOT EXISTS / ON CONFLICT; los borrados ya no encuentran filas).
-- Marcha atras: 2026-11-30-tipos-canales-marcha-atras.sql (los trabajos de prueba borrados no vuelven:
-- quedan en la copia de seguridad que se saca antes de aplicarla).

-- 1. Catalogos ---------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS printer_document_type (
    code varchar(10) PRIMARY KEY,
    name varchar(60) NOT NULL,
    is_active boolean NOT NULL DEFAULT TRUE
);
CREATE TABLE IF NOT EXISTS printer_channel (
    code varchar(40) PRIMARY KEY,
    name varchar(60) NOT NULL,
    is_active boolean NOT NULL DEFAULT TRUE
);
CREATE TABLE IF NOT EXISTS printer_source_system (
    code varchar(50) PRIMARY KEY,
    name varchar(60) NOT NULL,
    is_active boolean NOT NULL DEFAULT TRUE
);
-- Canal de cada departamento del operador (gesserca.fddepar.cod_dep); el que no esta, GENERAL.
CREATE TABLE IF NOT EXISTS printer_channel_department (
    cod_dep smallint PRIMARY KEY,
    channel varchar(40) NOT NULL REFERENCES printer_channel (code)
);

INSERT INTO printer_document_type (code, name) VALUES
    ('A', 'Albarán'), ('P', 'Presupuesto'), ('C', 'Contado'), ('T', 'Traspaso'), ('AB', 'Abono')
ON CONFLICT (code) DO NOTHING;

INSERT INTO printer_channel (code, name, is_active) VALUES
    ('AD360', 'AD360', TRUE),
    ('CALLCENTER', 'Call Center', TRUE),
    ('CARROCERIA', 'Carrocería', TRUE),
    ('TIENDA', 'Tienda', TRUE),
    ('GENERAL', 'General', TRUE),
    ('DEFAULT', 'Sin canal (transitorio)', FALSE)
ON CONFLICT (code) DO NOTHING;

INSERT INTO printer_source_system (code, name, is_active) VALUES
    ('ERPWEB', 'ERP web', TRUE),
    ('ERPPB', 'ERP antiguo', TRUE),
    ('AD360', 'AD360', TRUE),
    ('PRUEBA', 'Pruebas', TRUE),
    ('ERP', 'ERP (transitorio)', FALSE)
ON CONFLICT (code) DO NOTHING;

-- 113 CALL-CENTER, 17 CARROCERIAS; TIENDA: 1 MOSTRADOR, 2 ALMACEN, 3 REPARTO, 5 NOTAS, 10 RESPONSABLE TIENDA,
-- 11 SUSTITUTO REPARTO (usuario, 27/11/2026).
INSERT INTO printer_channel_department (cod_dep, channel) VALUES
    (113, 'CALLCENTER'), (17, 'CARROCERIA'),
    (1, 'TIENDA'), (2, 'TIENDA'), (3, 'TIENDA'), (5, 'TIENDA'), (10, 'TIENDA'), (11, 'TIENDA')
ON CONFLICT (cod_dep) DO NOTHING;

-- 2. Columnas del documento ------------------------------------------------------------------------------
ALTER TABLE printer_source_print_job
    ADD COLUMN IF NOT EXISTS cod_emp smallint,
    ADD COLUMN IF NOT EXISTS num_documento integer,
    ADD COLUMN IF NOT EXISTS papel varchar(80);
ALTER TABLE printer_print_job
    ADD COLUMN IF NOT EXISTS cod_emp smallint,
    ADD COLUMN IF NOT EXISTS num_documento integer,
    ADD COLUMN IF NOT EXISTS papel varchar(80);

-- 3. Trabajos de prueba -----------------------------------------------------------------------------------
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM printer_print_job WHERE external_job_id NOT LIKE 'PRUEBA-%')
       OR EXISTS (SELECT 1 FROM printer_source_print_job WHERE external_job_id NOT LIKE 'PRUEBA-%') THEN
        RAISE EXCEPTION 'Hay trabajos que no son de prueba: no se borra nada (c_88 D-88.17).';
    END IF;
END $$;
DELETE FROM printer_print_job_event e
 WHERE EXISTS (SELECT 1 FROM printer_print_job j WHERE j.job_id = e.job_id AND j.external_job_id LIKE 'PRUEBA-%');
DELETE FROM printer_print_job WHERE external_job_id LIKE 'PRUEBA-%';
DELETE FROM printer_source_print_job WHERE external_job_id LIKE 'PRUEBA-%';
-- Eventos huerfanos: de trabajos que ya no estan (85 en la copia el 30/11/2026, todos de pruebas anteriores).
DELETE FROM printer_print_job_event e
 WHERE NOT EXISTS (SELECT 1 FROM printer_print_job j WHERE j.job_id = e.job_id);

-- 4. Reglas -------------------------------------------------------------------------------------------------
DELETE FROM printer_routing_rule WHERE upper(trim(document_type)) = 'FACTURA' OR upper(trim(channel)) = 'WEB';
UPDATE printer_routing_rule SET document_type = 'T' WHERE upper(trim(document_type)) = 'TRASPASOS';
UPDATE printer_routing_rule SET document_type = 'A' WHERE upper(trim(document_type)) = 'ALBARAN';
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM printer_routing_rule r
                WHERE (r.document_type IS NOT NULL AND NOT EXISTS (SELECT 1 FROM printer_document_type t WHERE t.code = r.document_type))
                   OR (r.channel IS NOT NULL AND NOT EXISTS (SELECT 1 FROM printer_channel c WHERE c.code = r.channel))) THEN
        RAISE EXCEPTION 'Queda una regla con un tipo o un canal fuera de los catalogos: revisarla antes.';
    END IF;
END $$;

-- 5. Claves ajenas y canal por defecto ----------------------------------------------------------------------
ALTER TABLE printer_print_job ALTER COLUMN channel SET DEFAULT 'GENERAL';
DO $$
DECLARE
    fk record;
BEGIN
    FOR fk IN SELECT * FROM (VALUES
        ('printer_source_print_job', 'fk_printer_source_print_job_document_type', 'document_type', 'printer_document_type'),
        ('printer_source_print_job', 'fk_printer_source_print_job_channel', 'channel', 'printer_channel'),
        ('printer_source_print_job', 'fk_printer_source_print_job_source_system', 'source_system', 'printer_source_system'),
        ('printer_print_job', 'fk_printer_print_job_document_type', 'document_type', 'printer_document_type'),
        ('printer_print_job', 'fk_printer_print_job_channel', 'channel', 'printer_channel'),
        ('printer_print_job', 'fk_printer_print_job_source_system', 'source_system', 'printer_source_system'),
        ('printer_routing_rule', 'fk_printer_routing_rule_document_type', 'document_type', 'printer_document_type'),
        ('printer_routing_rule', 'fk_printer_routing_rule_channel', 'channel', 'printer_channel')
    ) AS v(tabla, nombre, columna, catalogo)
    LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = fk.nombre) THEN
            EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I FOREIGN KEY (%I) REFERENCES %I (code)',
                           fk.tabla, fk.nombre, fk.columna, fk.catalogo);
        END IF;
    END LOOP;
END $$;

-- 6. Indice unico del documento --------------------------------------------------------------------------
CREATE UNIQUE INDEX IF NOT EXISTS ix_printer_print_job_documento
    ON printer_print_job (cod_emp, document_type, num_documento, papel)
    WHERE num_documento IS NOT NULL;

-- 7. Permisos -------------------------------------------------------------------------------------------------
GRANT SELECT ON printer_document_type, printer_channel, printer_source_system, printer_channel_department
    TO impresoras_service;
