# Banco de pruebas del Worker

Mide cuánto tarda el Worker en sacar los trabajos, sin papel y sin tocar ninguna base real (ERP_SERCA `docs/impresion/c_88` §7, F4).

Piezas:
- **Impresoras IPP falsas** en `127.0.0.2`, `127.0.0.3`… puerto 631, con los tiempos medidos en las reales: aceptan en 0,6 s de media y 3,1 s el p95, e imprimen 1 a 3 s después.
  - `--colgadas=N`: las primeras N no contestan nunca al envío.
  - `--apagadas=N`: las siguientes N no escuchan.
- **Una base Postgres solo del banco.** El script se niega a usar una base que no sea local o cuyo nombre no empiece por `banco`: el Worker desplegado imprimiría lo que se meta en la copia.
- **El Worker real** contra esa base, arrancado aparte.

## Uso

```powershell
# 1. La base, una vez (Postgres 11, como producción)
docker run -d --name banco-impresion -e POSTGRES_USER=banco -e POSTGRES_PASSWORD=banco -e POSTGRES_DB=banco -p 127.0.0.1:55432:5432 postgres:11

# 2. El banco, desde ImpresorasServiceV1. Prepara la base y las impresoras, imprime la orden del Worker y espera.
node scripts/banco/banco.mjs --impresoras=8 --colgadas=1 --ritmo=60 --minutos=3

# 3. En otra consola, la orden que ha impreso el banco (el Worker, contra la base del banco)
```

Las variables del Worker mandan sobre el `.env` del repositorio, que apunta a la copia. El Worker se puede dejar en marcha entre corridas: cada corrida vacía las tablas y le devuelve el relevo.

Cuando el Worker toma el relevo, el banco hace esto:
1. mete `--rafaga` trabajos de golpe;
2. después mete `--ritmo` trabajos por minuto durante `--minutos`;
3. espera a que terminen, como mucho `--espera` minutos más;
4. escribe `banco-<corrida>.json`, con lo que tarda cada impresora en sacar y en confirmar (p50, p95 y máximo).

Para quitarlo: `docker rm -f banco-impresion`.

## Referencias de carga (c_88 §7)

- Pico normal: 19 trabajos por minuto; percentil 99 del minuto: 27; máximo: 130, de un proceso por lotes.
- Objetivo de F4: aguantar de 2 a 3 veces el pico sin que una impresora caída frene a las demás.
