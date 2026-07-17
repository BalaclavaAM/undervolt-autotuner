using Autotuner.Logging;
using Autotuner.Telemetry;

namespace Autotuner.Measurement
{
    public sealed record MeasuredRun(
        BenchResult Bench,
        TelemetryAggregate Telemetry,
        List<WheaEvent> Whea,
        bool OverTemp,
        bool Clean);

    // Una corrida instrumentada completa: benchmark + telemetría muestreada +
    // guard térmico + chequeo WHEA. Compartida por 'bench' y el sweep.
    public static class BenchExecutor
    {
        public static MeasuredRun Run(string exe, string size, RunLogger logger,
                                      CancellationToken externalCt, bool heartbeat = true)
        {
            var wheaBaseline = DateTime.Now;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            using var monitor = new HardwareMonitor();
            using var sampler = new TelemetrySampler(monitor, onOverTemp: (t, reason) =>
            {
                logger.LogAndPrint($"[GUARD TÉRMICO] {reason} — abortando benchmark.");
                cts.Cancel();
            });

            sampler.Start();
            var benchTask = Task.Run(() => YCruncherRunner.RunBench(
                exe, size, Path.Combine(Paths.LogsDir(), "y-cruncher"),
                line => logger.Log($"ycr| {line}"), cts.Token));

            // Heartbeat: sin esto la consola queda muda ~1 min y parece un hang.
            var started = DateTime.Now;
            while (!benchTask.Wait(TimeSpan.FromSeconds(10)))
            {
                if (heartbeat)
                {
                    var s = sampler.Latest;
                    Console.WriteLine($"  ... {(DateTime.Now - started).TotalSeconds:F0} s | Tctl {s?.TctlTemp:F1} °C | {s?.PackagePower:F1} W | {s?.MaxCoreClock:F0} MHz");
                }
            }

            var result = benchTask.Result;
            var telemetry = sampler.Stop();
            var whea = WheaMonitor.GetEventsSince(wheaBaseline);
            bool clean = result.Success && whea.Count == 0 && !sampler.OverTempTriggered;
            return new MeasuredRun(result, telemetry, whea, sampler.OverTempTriggered, clean);
        }
    }
}
