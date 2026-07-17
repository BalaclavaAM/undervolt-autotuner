// undervolt-autotuner
// Fase 1: control PawnIO/SMU (probe, set, reset)
// Fase 2: medición (bench = y-cruncher + telemetría + WHEA)
// Fase 3: orquestación (sweep = barrido 0→piso con plateau + recuperación de crash)

using Autotuner;
using Autotuner.Logging;
using Autotuner.Measurement;
using Autotuner.Orchestration;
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
    ["sweep", .. var rest]   => Commands.Sweep(rest),
    ["validate", .. var rest] => Commands.Validate(rest),
    ["resume"]               => SweepRunner.Resume(),
    _                        => Commands.Usage(),
};

static class Commands
{
    public static int Usage()
    {
        Console.WriteLine("undervolt-autotuner — Fases 1-3 (control + medición + orquestación)");
        Console.WriteLine();
        Console.WriteLine("Uso:");
        Console.WriteLine("  autotuner probe                      Valida PawnIO + SMU (solo lectura)");
        Console.WriteLine("  autotuner set --offset <N> [--yes]   Aplica Curve Optimizer all-core (N entre -40 y 0)");
        Console.WriteLine("  autotuner reset                      Restaura Curve Optimizer a 0");
        Console.WriteLine("  autotuner bench [--size <S>] [--label <texto>]");
        Console.WriteLine("                                       Benchmark Pi de y-cruncher con telemetría y WHEA");
        Console.WriteLine($"                                       Tamaños: {string.Join(", ", YCruncherRunner.ValidSizes)} (default 1b)");
        Console.WriteLine("  autotuner sweep [--size <S>] [--floor <N>] [--step <N>] [--runs <N>] [--yes]");
        Console.WriteLine("                                       Barrido 0→floor: por paso 1 warmup + runs benchmarks → mediana;");
        Console.WriteLine("                                       para en plateau (<2%), error de cómputo o WHEA. Restaura 0 al salir.");
        Console.WriteLine("                                       Defaults: --size 2.5b --floor -40 --step -5 --runs 3");
        Console.WriteLine("  autotuner validate --offset <N> [--minutes <M>] [--size <S>] [--yes]");
        Console.WriteLine("                                       Validación larga: cicla núcleo por núcleo (1 thread pineado)");
        Console.WriteLine("                                       con spot check + WHEA. Defaults: --minutes 60 --size 100m");
        Console.WriteLine("  autotuner resume                     Recuperación post-reboot (lo invoca la Scheduled Task)");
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
        if (!SmuSession.TryInit(smu)) return 1;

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
        if (!SmuSession.TryInit(smu)) return 1;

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
        if (!SmuSession.TryInit(smu)) return 1;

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

    // Benchmark suelto con telemetría, guard térmico y WHEA. No toca el SMU:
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
        Console.WriteLine("Guarda tu trabajo: el equipo queda bajo carga total y, con offset aplicado, podría reiniciarse.");
        Console.WriteLine();

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancelHandler;

        MeasuredRun run;
        try
        {
            Console.WriteLine($"Ejecutando y-cruncher bench {size} (Ctrl+C aborta; salida completa en el log)...");
            run = BenchExecutor.Run(exe, size, logger, cts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }

        Console.WriteLine();
        logger.LogAndPrint("Resultado:");
        logger.LogAndPrint($"  Benchmark:           Pi {size} — {(run.Bench.Cancelled ? "CANCELADO" : run.Bench.Success ? "OK" : $"FALLO (exit {run.Bench.ExitCode})")}");
        logger.LogAndPrint($"  Tiempo de cómputo:   {FmtSeconds(run.Bench.ComputationSeconds)}   <- métrica principal");
        logger.LogAndPrint($"  Wall time:           {FmtSeconds(run.Bench.WallSeconds)}");
        logger.LogAndPrint($"  Spot check:          {run.Bench.SpotCheck ?? "n/d"} [{(run.Bench.SpotCheckPassed ? "OK" : "FALLO")}]");
        logger.LogAndPrint($"  Temp máx (Tctl):     {FmtF(run.Telemetry.MaxTctl, "°C")}{(run.OverTemp ? "  [GUARD TÉRMICO DISPARADO]" : "")}");
        logger.LogAndPrint($"  Potencia máx/prom:   {FmtF(run.Telemetry.MaxPower, "W")} / {FmtF(run.Telemetry.AvgPower, "W")}");
        logger.LogAndPrint($"  Clock máx:           {FmtF(run.Telemetry.MaxClock, "MHz")}");
        logger.LogAndPrint($"  Muestras telemetría: {run.Telemetry.Samples}");
        logger.LogAndPrint($"  Eventos WHEA nuevos: {run.Whea.Count}");
        foreach (var ev in run.Whea)
            logger.LogAndPrint($"    [{ev.Time:HH:mm:ss}] Id={ev.Id} ({ev.Level}) {ev.Description}");
        if (run.Bench.ValidationFile != null)
            logger.Log($"validation file: {run.Bench.ValidationFile}");

        Console.WriteLine();
        Console.WriteLine(run.Clean
            ? "Corrida limpia: sin errores de cómputo ni eventos WHEA."
            : "Corrida NO limpia — revisa el detalle arriba (con offset aplicado esto indica inestabilidad).");
        return run.Clean ? 0 : 1;
    }

    public static int Validate(string[] rest)
    {
        var opt = new ValidateOptions();
        bool hasOffset = false;
        for (int i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--offset" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out int o):  opt.Offset = o; hasOffset = true; i++; break;
                case "--minutes" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out int m): opt.Minutes = m; i++; break;
                case "--size" when i + 1 < rest.Length: opt.Size = rest[++i]; break;
                case "--yes": opt.SkipConfirm = true; break;
                default:
                    Console.WriteLine($"Argumento no reconocido: {rest[i]}");
                    return Usage();
            }
        }
        if (!hasOffset)
        {
            Console.WriteLine("Falta --offset <N> (el valor a validar, p.ej. -20).");
            return 1;
        }
        return ValidateRunner.Run(opt);
    }

    public static int Sweep(string[] rest)
    {
        var opt = new SweepOptions();
        for (int i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--size" when i + 1 < rest.Length:  opt.Size = rest[++i]; break;
                case "--floor" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out int f): opt.Floor = f; i++; break;
                case "--step" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out int s):  opt.Step = s; i++; break;
                case "--runs" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out int r):  opt.RunsPerStep = r; i++; break;
                case "--yes": opt.SkipConfirm = true; break;
                default:
                    Console.WriteLine($"Argumento no reconocido: {rest[i]}");
                    return Usage();
            }
        }
        return SweepRunner.Run(opt);
    }

    private static string FmtSeconds(double? s)
        => s is double d ? $"{d:F3} s" : "n/d";

    private static string FmtF(float? v, string unit)
        => v is float f ? $"{f:F1} {unit}" : "n/d";
}
