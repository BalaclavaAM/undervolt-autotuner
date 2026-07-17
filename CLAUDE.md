# undervolt-autotuner

Herramienta CLI para Windows que encuentra automáticamente el límite útil de undervolt (Curve Optimizer) del CPU de un ASUS Zephyrus G14 2025.

## Hardware objetivo

- ASUS ROG Zephyrus G14 2025
- AMD Ryzen AI 9 HX 370 "Strix Point" — familia 0x1A, 12 núcleos (4× Zen 5 + 8× Zen 5c), boost hasta 5.1 GHz
- **Comportamiento clave:** los Ryzen recientes tienen protección contra crashes por undervolt. En vez de colgarse, el chip hace *clock stretching*: reduce silenciosamente la frecuencia efectiva. Por eso el "límite" NO se define por inestabilidad sino por el **punto de retornos decrecientes en rendimiento**. La herramienta debe medir score de benchmark por offset, no solo esperar crashes.

## Arquitectura

App de consola C# / .NET 8, tres capas:

### 1. Capa de control (escritura del Curve Optimizer)

- Vía SMU de Ryzen usando el driver **PawnIO** (firmado, compatible con Secure Boot). NO usar WinRing0 (bloqueado por Defender/Secure Boot).
- **Reutilizar el código de G-Helper** (clonado en `./reference/g-helper/`): las clases relevantes están bajo `app/` — busca el manejo de SMU/undervolt en `AsusACPI.cs`, `Mode/ModeControl.cs` y las clases de Ryzen SMU. Adaptar, no reinventar.
- Mecánica SMU (documentada en el port g-helper-linux, `docs/amd-undervolting.md`): comandos de mailbox con 6 argumentos uint32; antes de cualquier escritura, enviar la sonda de solo-lectura `GetDldoPsmMargin` para validar que el SMU responde.
- Los valores de CO son **volátiles**: se pierden en cada reboot. Esto es el mecanismo de seguridad — un crash siempre arranca en stock. Nunca persistir el offset en BIOS ni en arranque automático salvo acción explícita del usuario al final.
- Offsets negativos se codifican en complemento a dos sobre 20 bits (referencia: RyzenAdj `--set-coall`, p.ej. -30 = 0xFFFE2).

### 2. Capa de medición

- **Benchmark principal:** y-cruncher (binario en `./tools/y-cruncher/`, viene dentro de CoreCycler). Calcular Pi a un tamaño fijo (~2-3 min) como workload determinista. Ventaja doble: el tiempo de cómputo es la métrica de rendimiento Y y-cruncher valida sus propios resultados — un error de cómputo = offset inestable.
- **Telemetría:** paquete NuGet `LibreHardwareMonitorLib` (MPL-2.0) para temperatura, potencia y clocks. Requiere admin.
- **Errores WHEA:** leer el canal `Microsoft-Windows-WHEA-Logger` con `System.Diagnostics.Eventing.Reader.EventLogReader`. Evento ID 19 (corrected machine check) = señal temprana de offset inestable, aunque no haya crash.
- NO confiar en "effective clock" instantáneo como métrica (engañoso en cargas bursty); la métrica es el score/tiempo del benchmark bajo carga sostenida.

### 3. Capa de orquestación (máquina de estados)

- Estado persistido en JSON (`state.json`) ANTES de aplicar cada offset: `{ offsetActual, faseActual, resultados[], timestampInicio }`.
- **Sweep:** offset 0 → -40 en pasos de -5. Por cada paso: aplicar CO → warmups descartados + 3 corridas de y-cruncher → mediana → registrar (mediana, temp máx, potencia, eventos WHEA nuevos, errores de cómputo). El primer paso hace **soak adaptativo** (hasta 4 warmups, parando cuando 2 consecutivos difieren <1%): el benchmark es térmicamente limitado y medir la baseline con chasis frío la infla ~3%, enmascarando la mejora real del undervolt (observado 2026-07-17). Pasos siguientes: 1 warmup.
- **Detección de plateau:** el mejor offset es el de mejor mediana; el sweep para tras **2 pasos consecutivos** sin mejora ≥2% sobre el mejor, o ante WHEA/errores → el límite útil es el mejor offset. (Recalibrado 2026-07-17: el 1% original con corte a la primera es indistinguible del ruido — CV run-to-run medido ~2.3% en caliente.)
- **Recuperación de crash:** Scheduled Task registrada al inicio del run (librería NuGet `TaskScheduler`). Al arrancar Windows, si `state.json` indica un test en curso → ese offset se marca como fallido, se retoma desde el anterior. (Patrón de referencia: CoreCycler en `./reference/corecycler/`, que implementa resume post-reboot.)
- **Validación final:** al valor ganador, corrida larga estilo CoreCycler ciclando núcleo por núcleo (1 thread por núcleo físico, donde el boost es más alto y los undervolts fallan primero) con monitoreo WHEA continuo.

## Reglas de seguridad (no negociables)

1. Verificar al inicio: proceso elevado (admin), equipo conectado a AC, PawnIO disponible.
2. Guard térmico: abortar y restaurar offset 0 si Tctl ≥ 97°C sostenido 10 s, o ≥ 100°C (Tjmax) en cualquier muestra. (Recalibrado 2026-07-17: el umbral original de 95°C instantáneo abortaba corridas sanas en stock — Strix Point boostea a 95-96°C por diseño antes de que respondan los ventiladores.)
3. Piso duro de offset: -40. Nunca ir más allá.
4. Restaurar offset 0 al salir (normal o por excepción) — handler en `ProcessExit` y `CancelKeyPress`.
5. Antes de cada test, avisar al usuario que guarde su trabajo (el equipo puede reiniciarse por diseño).

## Repos de referencia (clonados localmente, solo lectura)

- `./reference/g-helper/` — seerge/g-helper: código SMU/ACPI a adaptar.
- `./reference/corecycler/` — sp00n/corecycler: patrón de resume post-reboot, config de y-cruncher/Prime95, chequeo WHEA en PowerShell.
- RyzenAdj (FlyGoat/RyzenAdj en GitHub): referencia de codificación de comandos SMU (`--set-coall`).

## Fases de desarrollo

1. **Spike de control:** leer estado del SMU, aplicar -5, verificar con telemetría, revertir a 0. Sin loop todavía. Esto valida PawnIO + SMU antes de construir nada más.
2. **Medición:** wrapper de y-cruncher con parsing de resultados + lector WHEA + telemetría LHM.
3. **Orquestador:** máquina de estados + sweep + persistencia + Scheduled Task de recuperación.
4. **Validación larga:** ciclado por núcleo del valor ganador.
5. **Reporte:** tabla final offset vs score/temp/potencia + recomendación.

## Convenciones

- Español en mensajes al usuario, inglés en código e identificadores.
- Logs a archivo con timestamps (`logs/run-YYYYMMDD-HHmmss.log`) — tras un crash, el log es la única evidencia de qué pasó.
- Commits pequeños por fase; nunca commitear `state.json` ni logs.