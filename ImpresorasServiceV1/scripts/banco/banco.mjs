// Banco de pruebas del Worker sin papel (ERP_SERCA docs/impresion/c_88 §7, F4): impresoras IPP falsas
// en 127.0.0.x:631, una base Postgres SOLO del banco y trabajos al ritmo que se pida. Mide cuánto tarda
// cada trabajo en salir y en confirmarse, y qué pasa con una impresora colgada o apagada.
//
// Uso, desde ImpresorasServiceV1 (ver scripts/banco/README.md):
//   node scripts/banco/banco.mjs --pg=postgres://banco:banco@127.0.0.1:55432/banco --ritmo=60 --minutos=5
// y, en otra consola, el Worker contra la misma base (lo imprime el propio script al arrancar).
//
// Opciones: --impresoras=8 --colgadas=1 --apagadas=0 --ritmo=60 (trabajos/min) --minutos=5
//           --rafaga=0 (trabajos de golpe al empezar) --espera=10 (min máx. para terminar)
import { readFileSync, writeFileSync } from "node:fs"
import { createServer } from "node:http"
import { createRequire } from "node:module"

const require = createRequire(import.meta.url)
const { Client } = (() => {
  try { return require("pg") }
  catch { return require("C:/Users/TANO CANOVAS/Documents/Dev/ERP_SERCA/erp/node_modules/pg") }
})()

const arg = Object.fromEntries(process.argv.slice(2).map((a) => a.replace(/^--/, "").split("=")))
const cfg = {
  pg: arg.pg ?? "postgres://banco:banco@127.0.0.1:55432/banco",
  impresoras: +(arg.impresoras ?? 8),
  colgadas: +(arg.colgadas ?? 1),
  apagadas: +(arg.apagadas ?? 0),
  ritmo: +(arg.ritmo ?? 60),
  minutos: +(arg.minutos ?? 5),
  rafaga: +(arg.rafaga ?? 0),
  espera: +(arg.espera ?? 10),
}

// Nunca contra una base de verdad: el Worker desplegado imprimiría lo que se meta aquí.
const u = new URL(cfg.pg)
if (!["127.0.0.1", "localhost"].includes(u.hostname) || !u.pathname.slice(1).startsWith("banco"))
  throw new Error("El banco solo trabaja con una base local cuyo nombre empiece por «banco».")

// --- Impresora IPP falsa (RFC 8010; lo que lee IppConfirmationService) ---
const T = { int: 0x21, bool: 0x22, enum: 0x23, kw: 0x44, mime: 0x49, name: 0x42, charset: 0x47, lang: 0x48 }
function atributo(tag, nombre, valor) {
  const v = tag === T.int || tag === T.enum ? Buffer.alloc(4) : tag === T.bool ? Buffer.from([valor ? 1 : 0]) : Buffer.from(String(valor))
  if (tag === T.int || tag === T.enum) v.writeInt32BE(valor)
  const n = Buffer.from(nombre)
  return Buffer.concat([Buffer.from([tag, n.length >> 8, n.length & 255]), n, Buffer.from([v.length >> 8, v.length & 255]), v])
}
const respuesta = (requestId, estado, grupos) =>
  Buffer.concat([
    Buffer.from([1, 1, estado >> 8, estado & 255]), requestId,
    Buffer.from([0x01]), atributo(T.charset, "attributes-charset", "utf-8"), atributo(T.lang, "attributes-natural-language", "en"),
    ...grupos.flatMap(([tag, attrs]) => [Buffer.from([tag]), ...attrs.map((a) => atributo(...a))]),
    Buffer.from([0x03]),
  ])
// Los atributos de la petición, hasta el documento.
function leerPeticion(b) {
  const out = { op: b.readUInt16BE(2), id: b.subarray(4, 8) }
  let i = 8, ultimo = ""
  while (i < b.length && b[i] !== 0x03) {
    if (b[i] <= 0x0f) { i++; continue }
    const tag = b[i], nl = b.readUInt16BE(i + 1), nombre = nl ? b.toString("utf8", i + 3, i + 3 + nl) : ultimo
    ultimo = nombre
    const vi = i + 3 + nl, vl = b.readUInt16BE(vi), v = b.subarray(vi + 2, vi + 2 + vl)
    out[nombre] = tag === T.int ? v.readInt32BE() : v.toString()
    i = vi + 2 + vl
  }
  return out
}
// Lo que tarda en aceptar un trabajo: 0,6 s de media y 3,1 s el p95 medidos (c_88 §7).
const aceptar = () => (Math.random() < 0.9 ? 300 + Math.random() * 500 : 1500 + Math.random() * 3800)

const impresoras = Array.from({ length: cfg.impresoras }, (_, k) => ({
  ip: `127.0.0.${k + 2}`,
  estado: k < cfg.colgadas ? "colgada" : k < cfg.colgadas + cfg.apagadas ? "apagada" : "normal",
  trabajos: new Map(),
  siguiente: 1,
  recibidos: 0,
}))
const servidores = []
for (const imp of impresoras.filter((i) => i.estado !== "apagada")) {
  const s = createServer((req, res) => {
    const partes = []
    req.on("data", (c) => partes.push(c))
    req.on("end", () => {
      const p = leerPeticion(Buffer.concat(partes))
      const ok = (grupos) => res.writeHead(200, { "content-type": "application/ipp" }).end(respuesta(p.id, 0, grupos))
      if (p.op === 0x0b)
        return ok([[0x04, [[T.enum, "printer-state", 3], [T.bool, "printer-is-accepting-jobs", true],
          [T.mime, "document-format-supported", "application/pdf"], [T.kw, "printer-state-reasons", "none"]]]])
      if (p.op === 0x02) {
        imp.recibidos++
        if (imp.estado === "colgada") return // no contesta nunca: el envío se queda esperando
        const id = imp.siguiente++
        // Imprime 1 a 3 s después de aceptarlo.
        imp.trabajos.set(id, { nombre: p["job-name"], fin: Date.now() + 1000 + Math.random() * 2000 })
        return setTimeout(() => ok([[0x02, [[T.int, "job-id", id], [T.enum, "job-state", 3]]]]), aceptar())
      }
      if (p.op === 0x09) {
        const t = imp.trabajos.get(p["job-id"])
        if (!t) return res.writeHead(200, { "content-type": "application/ipp" }).end(respuesta(p.id, 0x0406, []))
        const fin = Date.now() >= t.fin
        return ok([[0x02, [[T.enum, "job-state", fin ? 9 : 5],
          [T.kw, "job-state-reasons", fin ? "job-completed-successfully" : "job-printing"], [T.name, "job-name", t.nombre]]]])
      }
      return ok([]) // Get-Jobs (sin trabajos pendientes), Cancel-Job, Identify-Printer
    })
  })
  await new Promise((ok, ko) => s.once("error", ko).listen(631, imp.ip, ok))
  servidores.push(s)
}

// --- Base del banco ---
const db = new Client({ connectionString: cfg.pg })
await db.connect()
// Las tiendas son los almacenes del ERP (vista printer_store): en el banco, una fdalmacen mínima.
await db.query(`create schema if not exists gesserca;
  create table if not exists gesserca.fdalmacen (cod_alm smallint primary key, denominacion varchar(40), fec_baja date)`)
const { rows: [hay] } = await db.query("select to_regclass('printer_printer') is not null as hay")
if (!hay.hay) await db.query(readFileSync(new URL("../sql/crear-esquema.sql", import.meta.url), "utf8"))
await db.query(`insert into gesserca.fdalmacen select k, 'BANCO ' || k, null from generate_series(1, $1) k
  on conflict do nothing`, [cfg.impresoras])
await db.query(`truncate printer_print_job_event, printer_print_job, printer_source_print_job, printer_routing_rule,
  printer_printer restart identity cascade`)
await db.query("update printer_worker_lock set holder = null, heartbeat_utc = '1970-01-01'")
for (const [k, imp] of impresoras.entries()) {
  const { rows: [p] } = await db.query(`insert into printer_printer (printer_name, host, store_id, is_active, created_at_utc,
    updated_at_utc, ipp_supported) values ($1, $2, $3, true, now(), now(), true) returning printer_id`, [`BANCO-${k + 1}-${imp.estado}`, imp.ip, k + 1])
  await db.query(`insert into printer_routing_rule (priority, store_id, printer_id, is_active, valid_from_utc, created_by,
    created_at_utc, updated_at_utc) values (0, $1, $2, true, now() - interval '1 day', 'banco', now(), now())`, [k + 1, p.printer_id])
}

const cs = `Host=${u.hostname};Port=${u.port || 5432};Database=${u.pathname.slice(1)};Username=${decodeURIComponent(u.username)};Password=${decodeURIComponent(u.password)}`
console.log(`Banco listo: ${impresoras.length} impresoras (${impresoras.map((i) => `${i.ip} ${i.estado}`).join(", ")}).
Arranca el Worker en otra consola, desde ImpresorasServiceV1 (PowerShell):
  $env:ConnectionStrings__PrintQueue="${cs}"; $env:PGPASSWORD="${decodeURIComponent(u.password)}"; $env:PrintExecution__SoloIp="true"; $env:PrintExecution__UseRealSpooler="false"; $env:PdfRetention__Enabled="false"; $env:PageCounter__Enabled="false"; $env:Source__SourceSystem="PRUEBA"; $env:DOTNET_ENVIRONMENT="Production"; dotnet run --project src/ImpresorasService.Worker
Esperando a que el Worker tome el relevo…`)
while (!(await db.query("select holder from printer_worker_lock where id = 1 and heartbeat_utc > now() - interval '30 seconds' and holder is not null")).rowCount)
  await new Promise((r) => setTimeout(r, 1000))
console.log("Worker en marcha. Empieza la carga.")

// --- Carga ---
const PDF = Buffer.from("%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj 2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj 3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n")
const corrida = Date.now().toString(36)
const trabajos = new Map() // external_job_id → tiempos
let n = 0
async function meter() {
  const id = `banco-${corrida}-${++n}`
  const tienda = 1 + Math.floor(Math.random() * impresoras.length)
  trabajos.set(id, { tienda, entra: Date.now() })
  await db.query(`insert into printer_source_print_job (source_system, external_job_id, store_id, document_type, channel, pdf_blob)
    values ('PRUEBA', $1, $2, 'A', 'GENERAL', $3)`, [id, tienda, PDF])
}
for (let i = 0; i < cfg.rafaga; i++) await meter()
const total = cfg.rafaga + Math.round(cfg.ritmo * cfg.minutos)
const cada = 60_000 / cfg.ritmo
const inicio = Date.now()
const carga = (async () => {
  while (n < total) {
    await meter()
    await new Promise((r) => setTimeout(r, Math.max(0, inicio + (n - cfg.rafaga) * cada - Date.now())))
  }
})()

// --- Medida: el primer momento en que cada trabajo sale y en que se confirma ---
const ENVIADO = new Set(["SpoolAccepted", "PrintedConfirmed", "PrintedUnknown", "3", "4", "5"])
const FINAL = new Set(["PrintedConfirmed", "PrintedUnknown", "ErrorFinal", "Cancelled", "4", "5", "8", "7"])
const colgadas = new Set(impresoras.filter((i) => i.estado !== "normal").map((_, k) => k + 1))
const limite = inicio + (cfg.minutos + cfg.espera) * 60_000
for (;;) {
  const { rows } = await db.query(`select external_job_id as id, status from printer_print_job where external_job_id like $1`, [`banco-${corrida}-%`])
  const ahora = Date.now()
  for (const r of rows) {
    const t = trabajos.get(r.id)
    if (!t) continue
    t.estado = r.status
    if (ENVIADO.has(r.status)) t.sale ??= ahora
    if (r.status === "PrintedConfirmed" || r.status === "4") t.ok ??= ahora
  }
  const sanos = [...trabajos.values()].filter((t) => !colgadas.has(t.tienda))
  if ((n >= total && sanos.every((t) => FINAL.has(t.estado))) || ahora > limite) break
  await new Promise((r) => setTimeout(r, 1000))
}
await carga

// --- Informe ---
const pct = (xs, p) => (xs.length ? xs.sort((a, b) => a - b)[Math.min(xs.length - 1, Math.floor((p / 100) * xs.length))] / 1000 : null)
const resumen = (ts) => {
  const sale = ts.filter((t) => t.sale).map((t) => t.sale - t.entra)
  const ok = ts.filter((t) => t.ok).map((t) => t.ok - t.entra)
  return { trabajos: ts.length, salieron: sale.length, confirmados: ok.length,
    "sale p50 s": pct(sale, 50), "sale p95 s": pct(sale, 95), "sale máx s": pct(sale, 100), "confirma p95 s": pct(ok, 95) }
}
const todos = [...trabajos.values()]
const sanos = todos.filter((t) => !colgadas.has(t.tienda))
const informe = {
  config: cfg,
  duracion_min: +((Date.now() - inicio) / 60_000).toFixed(1),
  "trabajos/min que salen (sanas)": +(sanos.filter((t) => t.sale).length / ((Math.max(...sanos.map((t) => t.sale ?? 0)) - inicio) / 60_000)).toFixed(1),
  impresoras_sanas: resumen(sanos),
  impresoras_con_problema: resumen(todos.filter((t) => colgadas.has(t.tienda))),
  estados: Object.fromEntries(Object.entries(Object.groupBy(todos, (t) => t.estado ?? "sin ingerir")).map(([k, v]) => [k, v.length])),
  por_impresora: impresoras.map((i, k) => ({ ip: i.ip, estado: i.estado, recibidos: i.recibidos, ...resumen(todos.filter((t) => t.tienda === k + 1)) })),
}
console.table(informe.por_impresora)
console.log(JSON.stringify({ ...informe, por_impresora: undefined }, null, 2))
const fichero = `banco-${corrida}.json`
writeFileSync(fichero, JSON.stringify(informe, null, 2))
console.log(`Informe en ${fichero}. Para el Worker con Ctrl+C.`)
await db.end()
servidores.forEach((s) => s.close())
process.exit(0)
