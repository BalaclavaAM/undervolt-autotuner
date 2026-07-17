using Autotuner.Logging;
using Autotuner.Measurement;
using Autotuner.Pawn;

namespace Autotuner.Orchestration
{
    public sealed class SweepOptions
    {
        public string Size = "2.5b";
        public int Step = -5;
        public int Floor = -40;
        public int RunsPerStep = 3;
        public bool SkipConfirm;
    }

    public static class SweepRunner
    {
        // Calibrado 2026-07-17: CV run-to-run ~2.3% con chasis caliente (benchmark
        // térmicamente limitado). Con mediana de 3, una mejora < 2% es ruido.
        public const double PlateauThreshold = 0.02;

        private static RyzenSmuService? _smu;
        private static RunLogger? _logger;
        private static int _appliedOffset;

        public static int Run(SweepOptions opt)
        {
            Console.WriteLine($"== autotuner sweep (0 → {opt.Floor} paso {opt.Step}; por paso: 1 warmup + {opt.RunsPerStep}×{opt.Size} → mediana) ==");

            if (opt.Floor < CpuInfo.MinCpuOffset || opt.Floor >= 0 || opt.Step >= 0 || opt.RunsPerStep < 1)
            {
                Console.WriteLine($"Parámetros inválidos: floor en [{CpuInfo.MinCpuOffset}, -1] (piso duro {CpuInfo.MinCpuOffset}), step negativo, runs >= 1.");
                return 1;
            }
            if (!YCruncherRunner.ValidSizes.Contains(opt.Size))
            {
                Console.WriteLine($"Tamaño no soportado: {opt.Size}. Válidos: {string.Join(", ", YCruncherRunner.ValidSizes)}");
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

            string? exe = Paths.FindYCruncher();
            if (exe == null)
            {
                Console.WriteLine("No encontré tools\\y-cruncher\\y-cruncher.exe bajo la raíz del repo.");
                return 1;
            }

            long required = YCruncherRunner.EstimateRequiredBytes(opt.Size);
            if (SafetyChecks.PhysicalMemory() is (ulong avail, ulong total))
            {
                Console.WriteLine();
                Console.WriteLine($"Memoria física: {Gib(avail)} GiB libres de {Gib(total)} GiB (cada bench {opt.Size} necesita ~{Gib((ulong)required)} GiB).");
                if ((long)avail < required)
                {
                    Console.WriteLine("[FALLO] RAM disponible insuficiente — cierra aplicaciones antes del sweep.");
                    return 1;
                }
            }

            string statePath = SweepState.DefaultPath();
            if (SweepState.Load(statePath) is { Phase: "sweep" })
            {
                Console.WriteLine();
                Console.WriteLine($"Ya hay un sweep en curso según {statePath} — corre 'autotuner resume' para cerrarlo o borra el archivo.");
                return 1;
            }

            Console.WriteLine();
            using var smu = new RyzenSmuService();
            if (!SmuSession.TryInit(smu)) return 1;

            if (!opt.SkipConfirm)
            {
                Console.WriteLine();
                Console.WriteLine("ADVERTENCIA: el sweep aplica offsets progresivos y el equipo PUEDE reiniciarse por diseño.");
                Console.WriteLine("Guarda todo tu trabajo y cierra aplicaciones pesadas antes de continuar.");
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

            var state = new SweepState
            {
                RunId = DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                StartedAt = DateTime.Now,
                BenchSize = opt.Size,
                Step = opt.Step,
                Floor = opt.Floor,
                RunsPerStep = opt.RunsPerStep,
            };
            state.Save(statePath);

            string exePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("No pude determinar la ruta del ejecutable para la task de recuperación.");
            RecoveryTask.Register(exePath, Paths.FindRepoRoot()!);
            logger.LogAndPrint($"Task de recuperación registrada ('{RecoveryTask.TaskName}' → '{exePath} resume' al logon).");

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                logger.LogAndPrint("Ctrl+C recibido — abortando sweep y restaurando offset 0...");
                cts.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

            int? winner = null;
            string conclusion = "";
            try
            {
                StepResult? prev = null;
                for (int offset = 0; offset >= opt.Floor; offset += opt.Step)
                {
                    if (cts.IsCancellationRequested)
                    {
                        state.Phase = "aborted";
                        winner = prev?.Offset;
                        conclusion = $"Abortado por el usuario en offset {offset}. Último offset estable medido: {FmtOffset(winner)}.";
                        break;
                    }

                    // El sweep dura ~1 h: re-verificar AC en cada paso.
                    if (!SafetyChecks.IsOnAcPower())
                    {
                        state.Phase = "aborted";
                        winner = prev?.Offset;
                        conclusion = $"Abortado: el equipo se desconectó de AC antes del offset {offset}. Último estable: {FmtOffset(winner)}.";
                        logger.LogAndPrint(conclusion);
                        break;
                    }

                    logger.LogAndPrint("");
                    logger.LogAndPrint($"--- Paso: offset {offset} ---");

                    // Persistir ANTES de aplicar: si esto reinicia el equipo,
                    // resume sabrá qué offset fue el culpable.
                    state.CurrentOffset = offset;
                    state.CurrentStatus = "testing";
                    state.Save(statePath);

                    var status = smu.SetCoAll(offset);
                    logger.LogAndPrint($"SetCoAll({offset}) → {status}");
                    if (status != SmuStatus.OK)
                    {
                        state.Phase = "aborted";
                        winner = prev?.Offset;
                        conclusion = $"El SMU rechazó SetCoAll({offset}) ({status}). Último estable: {FmtOffset(winner)}.";
                        logger.LogAndPrint(conclusion);
                        break;
                    }
                    _appliedOffset = offset;

                    var step = RunStep(exe, opt, offset, logger, cts.Token);
                    state.Results.Add(step);
                    state.CurrentStatus = "idle";
                    state.Save(statePath);

                    if (cts.IsCancellationRequested)
                    {
                        state.Phase = "aborted";
                        winner = prev?.Offset;
                        conclusion = $"Abortado por el usuario durante el offset {offset}. Último estable: {FmtOffset(winner)}.";
                        break;
                    }

                    if (step.Failed)
                    {
                        state.Phase = "done";
                        winner = prev?.Offset;
                        conclusion = offset == 0
                            ? $"El sistema no es estable ni en stock ({step.FailReason}) — revisar hardware antes de continuar."
                            : $"Offset {offset} inestable ({step.FailReason}). Límite útil: {FmtOffset(winner)}.";
                        logger.LogAndPrint(conclusion);
                        break;
                    }

                    logger.LogAndPrint($"[offset {offset}] mediana: {step.MedianSeconds:F3} s");

                    if (prev?.MedianSeconds is double pm && step.MedianSeconds is double cm)
                    {
                        double improvement = (pm - cm) / pm;
                        logger.LogAndPrint($"[offset {offset}] mejora vs offset {prev.Offset}: {improvement * 100:+0.00;-0.00}%");
                        if (improvement < PlateauThreshold)
                        {
                            state.Phase = "done";
                            winner = prev.Offset;
                            conclusion = $"Plateau: offset {offset} rinde {improvement * 100:+0.00;-0.00}% vs {prev.Offset} (umbral {PlateauThreshold * 100:F0}%). Límite útil: {winner}.";
                            logger.LogAndPrint(conclusion);
                            break;
                        }
                    }

                    prev = step;
                }

                if (state.Phase == "sweep")
                {
                    // Loop agotado: llegamos al piso sin fallo ni plateau.
                    state.Phase = "done";
                    winner = prev?.Offset;
                    conclusion = $"Se alcanzó el piso duro {opt.Floor} sin fallos ni plateau. Límite útil: {FmtOffset(winner)} (acotado por el piso).";
                    logger.LogAndPrint(conclusion);
                }
            }
            finally
            {
                RestoreZeroBestEffort();
                RecoveryTask.Unregister();
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                Console.CancelKeyPress -= cancelHandler;
                logger.LogAndPrint("Curve Optimizer restaurado a 0 y task de recuperación eliminada.");
            }

            state.RecommendedOffset = winner;
            state.Conclusion = conclusion;
            state.Save(statePath);

            PrintReport(state);
            logger.Log($"reporte final: recomendado={FmtOffset(winner)} | {conclusion}");
            return state.Phase == "done" ? 0 : 1;
        }

        // 1 warmup (descartado de la mediana, pero cualquier error cuenta como
        // fallo del offset) + RunsPerStep corridas medidas.
        private static StepResult RunStep(string exe, SweepOptions opt, int offset,
                                          RunLogger logger, CancellationToken ct)
        {
            var step = new StepResult { Offset = offset };

            for (int i = 0; i <= opt.RunsPerStep; i++)
            {
                bool isWarmup = i == 0;
                if (ct.IsCancellationRequested) break;

                string label = isWarmup ? "warmup (descartado)" : $"medida {i}/{opt.RunsPerStep}";
                logger.LogAndPrint($"[offset {offset}] {label}...");

                var run = BenchExecutor.Run(exe, opt.Size, logger, ct);
                step.Runs.Add(new StepRun
                {
                    Seconds = run.Bench.ComputationSeconds,
                    SpotCheckPassed = run.Bench.SpotCheckPassed,
                    WheaCount = run.Whea.Count,
                    MaxTctl = run.Telemetry.MaxTctl,
                    MaxPower = run.Telemetry.MaxPower,
                    OverTemp = run.OverTemp,
                    Clean = run.Clean,
                    IsWarmup = isWarmup,
                });
                logger.LogAndPrint($"  → {(run.Bench.ComputationSeconds is double d ? $"{d:F3} s" : "n/d")}" +
                                   $" | spot {(run.Bench.SpotCheckPassed ? "OK" : "FALLO")}" +
                                   $" | WHEA {run.Whea.Count} | Tctl máx {run.Telemetry.MaxTctl:F1} °C");

                if (ct.IsCancellationRequested) break;

                if (!run.Clean)
                {
                    step.Failed = true;
                    step.FailReason =
                        !run.Bench.SpotCheckPassed && run.Bench.ComputationSeconds.HasValue ? "error de cómputo (spot check)" :
                        run.Whea.Count > 0 ? $"{run.Whea.Count} eventos WHEA" :
                        run.OverTemp ? "guard térmico" :
                        $"benchmark falló (exit {run.Bench.ExitCode})";
                    break;
                }
            }

            if (!step.Failed)
            {
                var measured = step.Runs.Where(r => !r.IsWarmup && r.Seconds.HasValue)
                                        .Select(r => r.Seconds!.Value).OrderBy(x => x).ToList();
                if (measured.Count > 0) step.MedianSeconds = measured[measured.Count / 2];
            }
            step.CompletedAt = DateTime.Now;
            return step;
        }

        public static int Resume()
        {
            Console.WriteLine("== autotuner resume (recuperación post-reboot) ==");
            string statePath = SweepState.DefaultPath();
            var state = SweepState.Load(statePath);

            if (state == null)
            {
                Console.WriteLine("No hay state.json — nada que recuperar.");
                RecoveryTask.Unregister();
                return 0;
            }
            if (state.Phase != "sweep" || state.CurrentStatus != "testing")
            {
                Console.WriteLine($"state.json no indica un test en curso (phase={state.Phase}, status={state.CurrentStatus}) — nada que recuperar.");
                RecoveryTask.Unregister();
                return 0;
            }

            using var logger = new RunLogger(Paths.LogsDir());
            int crashed = state.CurrentOffset ?? 0;
            var lastOk = state.Results.LastOrDefault(r => !r.Failed && r.MedianSeconds.HasValue);

            state.Results.Add(new StepResult
            {
                Offset = crashed,
                Failed = true,
                FailReason = "crash/reboot durante el test",
                CompletedAt = DateTime.Now,
            });
            state.CurrentStatus = "idle";
            state.Phase = "done";
            state.RecommendedOffset = lastOk?.Offset;
            state.Conclusion = $"El equipo se reinició probando el offset {crashed}. Límite útil: {FmtOffset(lastOk?.Offset)}. " +
                               "(El CO volvió a 0 automáticamente con el reboot.)";
            state.Save(statePath);
            RecoveryTask.Unregister();

            logger.LogAndPrint($"Detectado crash durante el offset {crashed} (state.json estaba en 'testing').");
            logger.LogAndPrint(state.Conclusion);
            PrintReport(state);

            Console.WriteLine();
            Console.WriteLine("Presiona ENTER para cerrar...");
            Console.ReadLine();
            return 0;
        }

        public static void PrintReport(SweepState state)
        {
            Console.WriteLine();
            Console.WriteLine("Resumen del sweep:");
            Console.WriteLine("  Offset | Mediana (s) | Δ% vs ant. | Tctl máx | WHEA | Estado");
            Console.WriteLine("  -------|-------------|------------|----------|------|-------");
            double? prevMedian = null;
            foreach (var r in state.Results)
            {
                string median = r.MedianSeconds is double m ? $"{m:F3}" : "n/d";
                string delta = (prevMedian is double pm && r.MedianSeconds is double cm)
                    ? $"{(pm - cm) / pm * 100:+0.00;-0.00}%" : "—";
                var temps = r.Runs.Where(x => x.MaxTctl.HasValue).Select(x => x.MaxTctl!.Value).ToList();
                string maxT = temps.Count > 0 ? $"{temps.Max():F1}" : "n/d";
                int whea = r.Runs.Sum(x => x.WheaCount);
                string estado = r.Failed ? $"FALLO: {r.FailReason}" : "OK";
                Console.WriteLine($"  {r.Offset,6} | {median,11} | {delta,10} | {maxT,8} | {whea,4} | {estado}");
                if (!r.Failed && r.MedianSeconds.HasValue) prevMedian = r.MedianSeconds;
            }
            Console.WriteLine();
            Console.WriteLine($"Conclusión: {state.Conclusion}");
            Console.WriteLine($"Offset recomendado: {FmtOffset(state.RecommendedOffset)}");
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

        private static string FmtOffset(int? o) => o?.ToString() ?? "ninguno";
        private static string Gib(ulong bytes) => (bytes / 1024.0 / 1024 / 1024).ToString("F1");
    }
}
