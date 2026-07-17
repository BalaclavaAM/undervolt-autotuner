using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Autotuner.Measurement
{
    public sealed record BenchResult(
        bool Success,
        int ExitCode,
        double? ComputationSeconds,
        double? WallSeconds,
        string? SpotCheck,
        bool SpotCheckPassed,
        string? ValidationFile,
        bool Cancelled,
        string RawOutput);

    // Wrapper del benchmark Pi de y-cruncher. La métrica de rendimiento es
    // "Total Computation Time"; y-cruncher además valida su propio resultado
    // (Spot Check) — un error de cómputo delata un offset inestable sin crash.
    public static class YCruncherRunner
    {
        private static readonly Regex Ansi     = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
        private static readonly Regex CompTime = new(@"Total Computation Time:\s*([\d.,]+)\s*seconds", RegexOptions.Compiled);
        private static readonly Regex WallTime = new(@"Start-to-End Wall Time:\s*([\d.,]+)\s*seconds", RegexOptions.Compiled);
        private static readonly Regex Spot     = new(@"Spot Check:\s*(.+)", RegexOptions.Compiled);
        private static readonly Regex ValFile  = new(@"Validation File:\s*(.+)", RegexOptions.Compiled);

        public static readonly string[] ValidSizes =
            { "25m", "50m", "100m", "250m", "500m", "1b", "2.5b", "5b" };

        // Tope duro contra hangs (prompts inesperados, thrashing): ningún tamaño
        // soportado debería acercarse a esto en este hardware (1b ≈ 23 s).
        public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(15);

        // RAM estimada en modo RAM: ~4.8 bytes por dígito decimal + overhead fijo.
        // (Medido: 1b usa ~4.7 GiB de working memory.)
        public static long EstimateRequiredBytes(string size)
        {
            double digits = size.ToLowerInvariant() switch
            {
                var s when s.EndsWith("m") => double.Parse(s[..^1], CultureInfo.InvariantCulture) * 1e6,
                var s when s.EndsWith("b") => double.Parse(s[..^1], CultureInfo.InvariantCulture) * 1e9,
                _ => 0,
            };
            return (long)(digits * 4.8) + 300_000_000;
        }

        // extraArgs: opciones adicionales del bench (p.ej. "-TD:1 -PF:none" para
        // single-thread). affinityMask: pin del proceso a CPUs lógicas concretas
        // (validación núcleo por núcleo); se aplica justo tras el Start, durante
        // la fase de detección de entorno, antes de que arranque el cómputo.
        public static BenchResult RunBench(
            string exePath, string size, string outputDir,
            Action<string>? onLine, CancellationToken ct,
            string? extraArgs = null, long? affinityMask = null)
        {
            Directory.CreateDirectory(outputDir);

            // pause:-2 nunca pausa (ni en error), colors:0 + status:none dan
            // stdout limpio y parseable, -od:0 no escribe archivos de dígitos.
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"skip-warnings pause:-2 colors:0 status:none priority:2 bench {size} {extraArgs ?? ""} -od:0 -o \"{outputDir}\"".Replace("  ", " "),
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
            };

            var output = new StringBuilder();
            bool cancelled = false;

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) => Collect(e.Data);
            process.ErrorDataReceived  += (_, e) => Collect(e.Data);

            void Collect(string? data)
            {
                if (data is null) return;
                string clean = Ansi.Replace(data, "");
                lock (output) output.AppendLine(clean);
                onLine?.Invoke(clean);
            }

            process.Start();
            if (affinityMask is long mask)
            {
                try { process.ProcessorAffinity = (IntPtr)mask; }
                catch { onLine?.Invoke("[warn] no se pudo fijar la afinidad del proceso"); }
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // stdin cerrado: cualquier prompt inesperado (p.ej. warning de memoria
            // esperando ENTER) lee EOF en vez de colgar el proceso para siempre.
            process.StandardInput.Close();

            using var reg = ct.Register(() =>
            {
                cancelled = true;
                try { process.Kill(entireProcessTree: true); } catch { }
            });

            bool timedOut = false;
            if (!process.WaitForExit((int)MaxDuration.TotalMilliseconds))
            {
                timedOut = true;
                onLine?.Invoke($"[timeout] y-cruncher superó {MaxDuration.TotalMinutes:F0} min — matando el proceso.");
                try { process.Kill(entireProcessTree: true); } catch { }
            }
            // Drena los streams async antes de leer el buffer.
            process.WaitForExit();

            string raw = output.ToString();
            double? comp = ParseSeconds(CompTime.Match(raw));
            double? wall = ParseSeconds(WallTime.Match(raw));
            string? spot = Spot.Match(raw) is { Success: true } sm ? sm.Groups[1].Value.Trim() : null;
            bool spotOk = spot?.StartsWith("Good through") == true;
            string? valFile = ValFile.Match(raw) is { Success: true } vm ? vm.Groups[1].Value.Trim() : null;

            bool success = !cancelled && !timedOut && process.ExitCode == 0 && comp.HasValue && spotOk;
            return new BenchResult(success, process.ExitCode, comp, wall, spot, spotOk, valFile, cancelled || timedOut, raw);
        }

        private static double? ParseSeconds(Match m)
        {
            if (!m.Success) return null;
            string s = m.Groups[1].Value.Replace(",", "");
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
        }
    }
}
