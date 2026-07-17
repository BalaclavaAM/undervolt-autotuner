// undervolt-autotuner — Fase 1: spike de control PawnIO/SMU (probe, set, reset).
// Fase 2: capa de medición (bench = y-cruncher + telemetría + WHEA).

using System.Reflection;
using Autotuner;
using Autotuner.Logging;
using Autotuner.Measurement;
using Autotuner.Pawn;
using Autotuner.Telemetry;

return args switch
{
    ["probe"]                => Commands.Probe(),
    ["set", "--offset", var v] when int.TryParse(v, out int offset)
                             => Commands.Set(offset, confirmed: false),
    ["set", "--offset", var v, "--yes"] when int.TryParse(v, out int offset)
                             => Commands.Set(offset, confirmed: true),
    ["reset"]                => Commands.Reset(),
    ["bench", .. var rest]   => Commands.Bench(rest),
    _                        => Commands.Usage(),
};

static class Commands
{
    public static int Usage()
    {
        Console.WriteLine("undervolt-autotuner — Fases 1-2 (control + medición)");
        Console.WriteLine();
        Console.WriteLine("Uso:");
        Console.WriteLine("  autotuner probe                      Valida PawnIO + SMU (solo lectura)");
        Console.WriteLine("  autotuner set --offset <N> [--yes]   Aplica Curve Optimizer all-core (N entre -40 y 0)");
        Console.WriteLine("  autotuner reset                      Restaura Curve Optimizer a 0");
        Console.WriteLine("  autotuner bench [--size <S>] [--label <texto>]");
        Console.WriteLine("                                       Benchmark Pi de y-cruncher con telemetría y WHEA");
        Console.WriteLine($"                                       Tamaños: {string.Join(", ", YCruncherRunner.ValidSizes)} (default 1b)");
        Console.WriteLine();
        Console.WriteLine("Todos los comandos requieren terminal elevada (admin).");
        return 2;
    }

    // Sonda de solo lectura: conecta PawnIO, carga el módulo RyzenSMU y consulta
    // codename + versión de SMU (ambas via mailbox, sin escribir estado) + registro
    // RSP del mailbox MP1. No envía ningún comando de escritura.
    public static int Probe()
    {
        Console.WriteLine("== autotuner probe (solo lectura) ==");
        Console.WriteLine();
        Console.WriteLine("Chequeos previos:");
        if (!SafetyChecks.RunPreflight())
        {
            Console.WriteLine();
            Console.WriteLine("Chequeos previos fallidos. No se tocó el SMU.");
            return 1;
        }

        Console.WriteLine();
        using var smu = new RyzenSmuService();
        if (!TryInitSmu(smu)) return 1;

        Console.WriteLine();
        Console.WriteLine("Sonda de mailbox MP1 (lectura de registro RSP):");
        if (!smu.ProbeMp1Mailbox(out uint cmd, out uint rsp, out uint arg, out uint rspValue))
        {
            Console.WriteLine("  [FALLO] No se pudo leer el registro RSP del mailbox MP1.");
            return 1;
        }
        Console.WriteLine($"  CMD=0x{cmd:X8}  RSP=0x{rsp:X8}  ARG=0x{arg:X8}");
        Console.WriteLine($"  Valor RSP actual: 0x{rspValue:X2} ({(rspValue != 0 ? "mailbox idle — SMU listo" : "mailbox ocupado o sin respuesta previa")})");

        Console.WriteLine();
        Console.WriteLine("Sonda OK: PawnIO + SMU responden. Listo para 'set --offset N'.");
        return 0;
    }

    public static int Set(int offset, bool confirmed)
    {
        if (offset < CpuInfo.MinCpuOffset || offset > CpuInfo.MaxCpuOffset)
        {
            Console.WriteLine($"Offset fuera de rango: {offset}. Rango permitido: [{CpuInfo.MinCpuOffset}, {CpuInfo.MaxCpuOffset}] (piso duro {CpuInfo.MinCpuOffset}).");
            return 1;
        }

        Console.WriteLine($"== autotuner set --offset {offset} ==");
        Console.WriteLine();
        Console.WriteLine("Chequeos previos:");
        if (!SafetyChecks.RunPreflight())
        {
            Console.WriteLine();
            Console.WriteLine("Chequeos previos fallidos. No se tocó el SMU.");
            return 1;
        }

        Console.WriteLine();
        using var smu = new RyzenSmuService();
        if (!TryInitSmu(smu)) return 1;

        Console.WriteLine();
        Console.WriteLine("Telemetría antes de aplicar:");
        using var monitor = new HardwareMonitor();
        var before = monitor.TakeSnapshot();
        HardwareMonitor.PrintSnapshot("pre-offset", before);

        if (!confirmed)
        {
            Console.WriteLine();
            Console.Write($"¿Aplicar Curve Optimizer {offset} all-core? El valor es volátil (un reboot lo limpia). Escribe 'si' para continuar: ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "si", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Cancelado. No se tocó el SMU.");
                return 1;
            }
        }

        Console.WriteLine();
        var status = smu.SetCoAll(offset);
        Console.WriteLine($"SetCoAll({offset}) → {status}");
        if (status != SmuStatus.OK)
        {
            Console.WriteLine("El SMU rechazó el comando. El offset NO quedó aplicado.");
            return 1;
        }

        Thread.Sleep(1000);
        Console.WriteLine();
        Console.WriteLine("Telemetría después de aplicar:");
        var after = monitor.TakeSnapshot();
        HardwareMonitor.PrintSnapshot("post-offset", after);

        Console.WriteLine();
        Console.WriteLine($"Offset {offset} aplicado (status SMU OK). Nota: en Strix Point no hay read-back del CO;");
        Console.WriteLine("la confirmación fuerte llega midiendo bajo carga con 'autotuner bench'. 'autotuner reset' lo revierte, o un reboot.");
        return 0;
    }

    public static int Reset()
    {
        Console.WriteLine("== autotuner reset ==");
        Console.WriteLine();
        Console.WriteLine("Chequeos previos:");
        // Restaurar a stock siempre debe ser posible: no exigimos AC aquí.
        if (!SafetyChecks.IsAdministrator())
        {
            Console.WriteLine("  [FALLO] Ejecuta desde una terminal como administrador.");
            return 1;
        }
        Console.WriteLine("  [OK] Proceso elevado (admin)");

        using var smu = new RyzenSmuService();
        if (!TryInitSmu(smu)) return 1;

        var status = smu.SetCoAll(0);
        Console.WriteLine($"SetCoAll(0) → {status}");
        if (status != SmuStatus.OK)
        {
            Console.WriteLine("El SMU rechazó el comando de reset. Un reboot también restaura stock.");
            return 1;
        }

        Console.WriteLine("Curve Optimizer restaurado a 0 (stock).");
        return 0;
    }

    // Benchmark Pi de y-cruncher con muestreo de telemetría (1 s), guard térmico
    // de 95 °C y chequeo de eventos WHEA nuevos al terminar. No toca el SMU:
    // mide el estado actual del CPU, sea stock o con un offset ya aplicado.
    public static int Bench(string[] rest)
    {
        string size = "1b";
        string label = "";
        for (int i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--size" when i + 1 < rest.Length:  size = rest[++i]; break;
                case "--label" when i + 1 < rest.Length: label = rest[++i]; break;
                default:
                    Console.WriteLine($"Argumento no reconocido: {rest[i]}");
                    return Usage();
            }
        }

        if (!YCruncherRunner.ValidSizes.Contains(size))
        {
            Console.WriteLine($"Tamaño no soportado: {size}. Válidos: {string.Join(", ", YCruncherRunner.ValidSizes)}");
            return 1;
        }

        Console.WriteLine($"== autotuner bench --size {size}{(label == "" ? "" : $" --label {label}")} ==");
        Console.WriteLine();
        Console.WriteLine("Chequeos previos:");
        if (!SafetyChecks.RunPreflight())
        {
            Console.WriteLine();
            Console.WriteLine("Chequeos previos fallidos.");
            return 1;
        }

        string? exe = Paths.FindYCruncher();
        if (exe == null)
        {
            Console.WriteLine();
            Console.WriteLine("No encontré tools\\y-cruncher\\y-cruncher.exe bajo la raíz del repo.");
            return 1;
        }

        // y-cruncher se queda esperando confirmación si no hay RAM física libre
        // suficiente; mejor fallar rápido acá con un mensaje accionable.
        long required = YCruncherRunner.EstimateRequiredBytes(size);
        if (SafetyChecks.PhysicalMemory() is (ulong avail, ulong total))
        {
            Console.WriteLine();
            Console.WriteLine($"Memoria física: {avail / 1024.0 / 1024 / 1024:F1} GiB libres de {total / 1024.0 / 1024 / 1024:F1} GiB (bench {size} necesita ~{required / 1024.0 / 1024 / 1024:F1} GiB).");
            if ((long)avail < required)
            {
                Console.WriteLine("[FALLO] RAM disponible insuficiente — cierra aplicaciones (navegador, etc.) o usa un tamaño menor.");
                return 1;
            }
        }

        using var logger = new RunLogger(Paths.LogsDir());
        logger.Log($"bench size={size} label='{label}' exe={exe}");
        logger.Log($"cpu={CpuInfo.Name}");
        Console.WriteLine();
        Console.WriteLine($"Log: {logger.FilePath}");
        Console.WriteLine("Guarda tu trabajo: el equipo queda bajo carga total ~1-3 min y, con offset aplicado, podría reiniciarse.");
        Console.WriteLine();

        var wheaBaseline = DateTime.Now;
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancelHandler;

        using var monitor = new HardwareMonitor();
        using var sampler = new TelemetrySampler(monitor, onOverTemp: (t, reason) =>
        {
            logger.LogAndPrint($"[GUARD TÉRMICO] {reason} — abortando benchmark.");
            cts.Cancel();
        });

        BenchResult result;
        try
        {
            sampler.Start();
            Console.WriteLine($"Ejecutando y-cruncher bench {size} (Ctrl+C aborta; salida completa en el log)...");
            var benchTask = Task.Run(() => YCruncherRunner.RunBench(
                exe, size, Path.Combine(Paths.LogsDir(), "y-cruncher"),
                line => logger.Log($"ycr| {line}"), cts.Token));

            // Heartbeat: sin esto la consola queda muda ~1 min y parece un hang.
            var started = DateTime.Now;
            while (!benchTask.Wait(TimeSpan.FromSeconds(10)))
            {
                var s = sampler.Latest;
                Console.WriteLine($"  ... {(DateTime.Now - started).TotalSeconds:F0} s | Tctl {s?.TctlTemp:F1} °C | {s?.PackagePower:F1} W | {s?.MaxCoreClock:F0} MHz");
            }
            result = benchTask.Result;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }

        var telemetry = sampler.Stop();
        var wheaEvents = WheaMonitor.GetEventsSince(wheaBaseline);

        Console.WriteLine();
        logger.LogAndPrint("Resultado:");
        logger.LogAndPrint($"  Benchmark:           Pi {size} — {(result.Cancelled ? "CANCELADO" : result.Success ? "OK" : $"FALLO (exit {result.ExitCode})")}");
        logger.LogAndPrint($"  Tiempo de cómputo:   {FmtSeconds(result.ComputationSeconds)}   <- métrica principal");
        logger.LogAndPrint($"  Wall time:           {FmtSeconds(result.WallSeconds)}");
        logger.LogAndPrint($"  Spot check:          {result.SpotCheck ?? "n/d"} [{(result.SpotCheckPassed ? "OK" : "FALLO")}]");
        logger.LogAndPrint($"  Temp máx (Tctl):     {FmtF(telemetry.MaxTctl, "°C")}{(sampler.OverTempTriggered ? "  [GUARD TÉRMICO DISPARADO]" : "")}");
        logger.LogAndPrint($"  Potencia máx/prom:   {FmtF(telemetry.MaxPower, "W")} / {FmtF(telemetry.AvgPower, "W")}");
        logger.LogAndPrint($"  Clock máx:           {FmtF(telemetry.MaxClock, "MHz")}");
        logger.LogAndPrint($"  Muestras telemetría: {telemetry.Samples}");
        logger.LogAndPrint($"  Eventos WHEA nuevos: {wheaEvents.Count}");
        foreach (var ev in wheaEvents)
            logger.LogAndPrint($"    [{ev.Time:HH:mm:ss}] Id={ev.Id} ({ev.Level}) {ev.Description}");
        if (result.ValidationFile != null)
            logger.Log($"validation file: {result.ValidationFile}");

        bool clean = result.Success && wheaEvents.Count == 0 && !sampler.OverTempTriggered;
        Console.WriteLine();
        Console.WriteLine(clean
            ? "Corrida limpia: sin errores de cómputo ni eventos WHEA."
            : "Corrida NO limpia — revisa el detalle arriba (con offset aplicado esto indica inestabilidad).");
        return clean ? 0 : 1;
    }

    // Inicializa PawnIO + módulo RyzenSMU y aplica el gate de familia:
    // este spike es exclusivamente para Strix Point (G14 2025 / Ryzen AI 9 HX 370).
    private static bool TryInitSmu(RyzenSmuService smu)
    {
        Console.WriteLine("Inicializando PawnIO + módulo RyzenSMU:");
        if (!smu.Initialize(Assembly.GetExecutingAssembly()))
        {
            Console.WriteLine("  [FALLO] No se pudo conectar a PawnIO o cargar el módulo RyzenSMU.bin.");
            return false;
        }

        Console.WriteLine($"  Codename SMU:  {smu.CpuCodeName} (familia {smu.Family})");
        Console.WriteLine($"  Versión SMU:   0x{smu.SmuVersion:X8} ({FormatSmuVersion(smu.SmuVersion)})");

        if (smu.Family != CpuFamily.StrixPoint)
        {
            Console.WriteLine($"  [FALLO] Familia {smu.Family} no es StrixPoint — este spike solo soporta el G14 2025 (Ryzen AI 9 HX 370). Abortando.");
            return false;
        }
        Console.WriteLine("  [OK] Familia StrixPoint confirmada.");
        return true;
    }

    private static string FormatSmuVersion(uint v)
        => $"{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";

    private static string FmtSeconds(double? s)
        => s is double d ? $"{d:F3} s" : "n/d";

    private static string FmtF(float? v, string unit)
        => v is float f ? $"{f:F1} {unit}" : "n/d";
}
