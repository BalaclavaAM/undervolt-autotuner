using System.Diagnostics;
using Autotuner.Logging;
using Autotuner.Measurement;
using Autotuner.Pawn;
using Autotuner.Telemetry;

namespace Autotuner.Orchestration
{
    public sealed class ValidateOptions
    {
        public int Offset;
        public int Minutes = 60;
        public string Size = "100m";
        public bool SkipConfirm;
    }

    // Fase 4: validación larga del offset candidato ciclando núcleo por núcleo
    // (1 thread pineado por núcleo físico, donde el boost es máximo y los
    // undervolts fallan primero), con spot check de y-cruncher por corrida y
    // monitoreo WHEA continuo. Patrón de referencia: CoreCycler.
    public static class ValidateRunner
    {
        private static RyzenSmuService? _smu;
        private static RunLogger? _logger;
        private static int _appliedOffset;

        public static int Run(ValidateOptions opt)
        {
            Console.WriteLine($"== autotuner validate --offset {opt.Offset} --minutes {opt.Minutes} (por núcleo: bench {opt.Size} single-thread) ==");

            if (opt.Offset < CpuInfo.MinCpuOffset || opt.Offset > CpuInfo.MaxCpuOffset)
            {
                Console.WriteLine($"Offset fuera de rango: {opt.Offset}. Rango: [{CpuInfo.MinCpuOffset}, {CpuInfo.MaxCpuOffset}].");
                return 1;
            }
            if (opt.Minutes < 1 || !YCruncherRunner.ValidSizes.Contains(opt.Size))
            {
                Console.WriteLine("Parámetros inválidos (minutes >= 1, size soportado).");
                return 1;
            }

            Console.WriteLine();
            Console.WriteLine("Chequeos previos:");
            if (!SafetyChecks.RunPreflight())
            {
                Console.WriteLine();
                Console.WriteLine("Chequeos previos fallidos. No se tocó el SMU.");
                return 1;
            }

            string? worker = Paths.FindYCruncherWorker();
            if (worker == null)
            {
                Console.WriteLine("No encontré el binario ZN5 de y-cruncher en tools\\y-cruncher\\Binaries.");
                return 1;
            }

            // Strix Point: 24 CPUs lógicas, SMT 2x -> 12 núcleos físicos; la CPU
            // lógica par 2*i es el primer thread del núcleo i (topología reportada
            // por y-cruncher: physical = even{0-22}).
            int physicalCores = Environment.ProcessorCount / 2;

            string statePath = SweepState.DefaultPath();
            SweepState.ArchiveExisting(statePath);

            Console.WriteLine();
            using var smu = new RyzenSmuService();
            if (!SmuSession.TryInit(smu)) return 1;

            if (!opt.SkipConfirm)
            {
                Console.WriteLine();
                Console.WriteLine($"ADVERTENCIA: se aplicará el offset {opt.Offset} durante ~{opt.Minutes} min de carga por núcleo.");
                Console.WriteLine("El equipo PUEDE reiniciarse. Guarda todo tu trabajo antes de continuar.");
                Console.Write("Escribe 'si' para arrancar: ");
                if (!string.Equals(Console.ReadLine()?.Trim(), "si", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Cancelado. No se tocó el SMU.");
                    return 1;
                }
            }

            using var logger = new RunLogger(Paths.LogsDir());
            _logger = logger;
            _smu = smu;
            Console.WriteLine();
            logger.LogAndPrint($"Log: {logger.FilePath}");
            logger.LogAndPrint($"Núcleos físicos a ciclar: {physicalCores} (CPU lógica par por núcleo)");

            var state = new SweepState
            {
                RunId = DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                StartedAt = DateTime.Now,
                Phase = "validate",
                BenchSize = opt.Size,
                RunsPerStep = 0,
                CurrentOffset = opt.Offset,
                CurrentStatus = "testing",
            };
            var step = new StepResult { Offset = opt.Offset };
            state.Results.Add(step);
            state.Save(statePath);

            string exePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("No pude determinar la ruta del ejecutable para la task de recuperación.");
            RecoveryTask.Register(exePath, Paths.FindRepoRoot()!);
            logger.LogAndPrint($"Task de recuperación registrada ('{RecoveryTask.TaskName}').");

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                logger.LogAndPrint("Ctrl+C recibido — abortando validación y restaurando offset 0...");
                cts.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

            var perCore = new Dictionary<int, List<double>>();
            for (int c = 0; c < physicalCores; c++) perCore[c] = new List<double>();

            bool failed = false;
            string? failReason = null;
            int? failedCore = null;
            int totalRuns = 0;

            using var monitor = new HardwareMonitor();
            using var sampler = new TelemetrySampler(monitor, onOverTemp: (t, reason) =>
            {
                logger.LogAndPrint($"[GUARD TÉRMICO] {reason} — abortando validación.");
                cts.Cancel();
            });

            try
            {
                var status = smu.SetCoAll(opt.Offset);
                logger.LogAndPrint($"SetCoAll({opt.Offset}) → {status}");
                if (status != SmuStatus.OK)
                {
                    logger.LogAndPrint("El SMU rechazó el offset — abortando.");
                    return 1;
                }
                _appliedOffset = opt.Offset;

                sampler.Start();
                var deadline = DateTime.Now.AddMinutes(opt.Minutes);
                logger.LogAndPrint($"Validando hasta {deadline:HH:mm:ss} (Ctrl+C aborta)...");

                var sw = Stopwatch.StartNew();
                while (DateTime.Now < deadline && !cts.IsCancellationRequested && !failed)
                {
                    for (int core = 0; core < physicalCores; core++)
                    {
                        if (DateTime.Now >= deadline || cts.IsCancellationRequested) break;

                        var runStart = DateTime.Now;
                        long mask = 1L << (2 * core);
                        var result = YCruncherRunner.RunBench(
                            worker, opt.Size, Path.Combine(Paths.LogsDir(), "y-cruncher"),
                            line => logger.Log($"ycr[c{core}]| {line}"), cts.Token,
                            extraArgs: "-TD:1 -PF:none", affinityMask: mask);
                        var whea = WheaMonitor.GetEventsSince(runStart);
                        totalRuns++;

                        bool clean = result.Success && whea.Count == 0;
                        if (result.ComputationSeconds is double secs) perCore[core].Add(secs);

                        string tag = clean ? "ok" : "FALLO";
                        logger.LogAndPrint($"  [núcleo {core,2}] {(result.ComputationSeconds is double d ? $"{d,6:F2} s" : "   n/d")} | spot {(result.SpotCheckPassed ? "OK" : "FALLO")} | WHEA {whea.Count} | Tctl {sampler.Latest?.TctlTemp:F0} °C | {tag}");

                        step.Runs.Add(new StepRun
                        {
                            Seconds = result.ComputationSeconds,
                            SpotCheckPassed = result.SpotCheckPassed,
                            WheaCount = whea.Count,
                            MaxTctl = sampler.Latest?.TctlTemp,
                            Clean = clean,
                        });
                        state.Save(statePath);

                        if (cts.IsCancellationRequested) break;
                        if (!clean)
                        {
                            failed = true;
                            failedCore = core;
                            failReason =
                                !result.SpotCheckPassed && result.ComputationSeconds.HasValue ? "error de cómputo (spot check)" :
                                whea.Count > 0 ? $"{whea.Count} eventos WHEA" :
                                $"benchmark falló (exit {result.ExitCode})";
                            foreach (var ev in whea)
                                logger.LogAndPrint($"    WHEA [{ev.Time:HH:mm:ss}] Id={ev.Id} ({ev.Level}) {ev.Description}");
                            break;
                        }
                    }
                }

                bool aborted = cts.IsCancellationRequested;
                step.Failed = failed;
                step.FailReason = failed ? $"núcleo {failedCore}: {failReason}" : null;
                step.CompletedAt = DateTime.Now;
                state.CurrentStatus = "idle";
                state.Phase = aborted ? "aborted" : "done";
                state.RecommendedOffset = failed || aborted ? null : opt.Offset;
                state.Conclusion = failed
                    ? $"Offset {opt.Offset} FALLÓ la validación en el núcleo {failedCore} ({failReason}) tras {sw.Elapsed.TotalMinutes:F1} min. Probar un offset más conservador."
                    : aborted
                    ? $"Validación de {opt.Offset} abortada a los {sw.Elapsed.TotalMinutes:F1} min ({totalRuns} corridas limpias hasta ahí) — sin veredicto."
                    : $"Offset {opt.Offset} VALIDADO: {sw.Elapsed.TotalMinutes:F1} min, {totalRuns} corridas por núcleo, 0 errores, 0 WHEA.";
                state.Save(statePath);
            }
            finally
            {
                RestoreZeroBestEffort();
                RecoveryTask.Unregister();
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                Console.CancelKeyPress -= cancelHandler;
                logger.LogAndPrint("Curve Optimizer restaurado a 0 y task de recuperación eliminada.");
            }

            var agg = sampler.Stop();

            Console.WriteLine();
            logger.LogAndPrint("Resumen de validación por núcleo:");
            logger.LogAndPrint("  Núcleo | Corridas | Mediana (s) | Peor (s)");
            foreach (var (core, seconds) in perCore.OrderBy(kv => kv.Key))
            {
                if (seconds.Count == 0) { logger.LogAndPrint($"  {core,6} |        0 |         n/d |      n/d"); continue; }
                var sorted = seconds.OrderBy(x => x).ToList();
                logger.LogAndPrint($"  {core,6} | {sorted.Count,8} | {sorted[sorted.Count / 2],11:F2} | {sorted[^1],8:F2}");
            }
            logger.LogAndPrint($"  Temp máx global: {agg.MaxTctl:F1} °C | Potencia máx: {agg.MaxPower:F1} W");
            Console.WriteLine();
            logger.LogAndPrint($"Conclusión: {state.Conclusion}");

            return state.Phase == "done" && !failed ? 0 : 1;
        }

        private static void OnProcessExit(object? sender, EventArgs e) => RestoreZeroBestEffort();

        private static void RestoreZeroBestEffort()
        {
            try
            {
                if (_smu != null && _appliedOffset != 0)
                {
                    var s = _smu.SetCoAll(0);
                    _logger?.Log($"restore: SetCoAll(0) → {s}");
                    if (s == SmuStatus.OK) _appliedOffset = 0;
                }
            }
            catch { }
        }
    }
}
