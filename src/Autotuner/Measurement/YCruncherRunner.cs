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

        public static BenchResult RunBench(
            string exePath, string size, string outputDir,
            Action<string>? onLine, CancellationToken ct)
        {
            Directory.CreateDirectory(outputDir);

            // pause:-2 nunca pausa (ni en error), colors:0 + status:none dan
            // stdout limpio y parseable, -od:0 no escribe archivos de dígitos.
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"skip-warnings pause:-2 colors:0 status:none priority:2 bench {size} -od:0 -o \"{outputDir}\"",
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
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
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var reg = ct.Register(() =>
            {
                cancelled = true;
                try { process.Kill(entireProcessTree: true); } catch { }
            });

            process.WaitForExit();
            // Drena los streams async antes de leer el buffer.
            process.WaitForExit();

            string raw = output.ToString();
            double? comp = ParseSeconds(CompTime.Match(raw));
            double? wall = ParseSeconds(WallTime.Match(raw));
            string? spot = Spot.Match(raw) is { Success: true } sm ? sm.Groups[1].Value.Trim() : null;
            bool spotOk = spot?.StartsWith("Good through") == true;
            string? valFile = ValFile.Match(raw) is { Success: true } vm ? vm.Groups[1].Value.Trim() : null;

            bool success = !cancelled && process.ExitCode == 0 && comp.HasValue && spotOk;
            return new BenchResult(success, process.ExitCode, comp, wall, spot, spotOk, valFile, cancelled, raw);
        }

        private static double? ParseSeconds(Match m)
        {
            if (!m.Success) return null;
            string s = m.Groups[1].Value.Replace(",", "");
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
        }
    }
}
