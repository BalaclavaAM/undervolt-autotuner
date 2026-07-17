using System.Text.Json;

namespace Autotuner.Orchestration
{
    public sealed class StepRun
    {
        public double? Seconds { get; set; }
        public bool SpotCheckPassed { get; set; }
        public int WheaCount { get; set; }
        public float? MaxTctl { get; set; }
        public float? MaxPower { get; set; }
        public bool OverTemp { get; set; }
        public bool Clean { get; set; }
        public bool IsWarmup { get; set; }
    }

    public sealed class StepResult
    {
        public int Offset { get; set; }
        public List<StepRun> Runs { get; set; } = new();
        public double? MedianSeconds { get; set; }
        public bool Failed { get; set; }
        public string? FailReason { get; set; }
        public DateTime CompletedAt { get; set; }
    }

    // Estado persistido ANTES de aplicar cada offset: si el equipo se reinicia
    // a mitad de un test, CurrentStatus=="testing" delata el offset culpable.
    public sealed class SweepState
    {
        public int SchemaVersion { get; set; } = 1;
        public string RunId { get; set; } = "";
        public DateTime StartedAt { get; set; }
        public string Phase { get; set; } = "sweep";        // sweep | done | aborted
        public string BenchSize { get; set; } = "2.5b";
        public int Step { get; set; } = -5;
        public int Floor { get; set; } = -40;
        public int RunsPerStep { get; set; } = 3;
        public int? CurrentOffset { get; set; }
        public string CurrentStatus { get; set; } = "idle"; // idle | testing
        public List<StepResult> Results { get; set; } = new();
        public int? RecommendedOffset { get; set; }
        public string? Conclusion { get; set; }

        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

        public static string DefaultPath()
            => Path.Combine(Paths.FindRepoRoot() ?? Environment.CurrentDirectory, "state.json");

        // Escritura atómica (tmp + move): un crash a mitad de un Save no puede
        // dejar un state.json corrupto — es la única evidencia post-reboot.
        public void Save(string path)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }

        public static SweepState? Load(string path)
        {
            if (!File.Exists(path)) return null;
            try { return JsonSerializer.Deserialize<SweepState>(File.ReadAllText(path)); }
            catch { return null; }
        }

        // Archiva el state.json anterior a logs/ antes de que un run nuevo lo
        // sobreescriba — las curvas de sweeps previos son insumo del reporte.
        public static void ArchiveExisting(string path)
        {
            var previous = Load(path);
            if (previous == null) return;
            Directory.CreateDirectory(Paths.LogsDir());
            string dest = Path.Combine(Paths.LogsDir(), $"state-{previous.Phase}-{previous.RunId}.json");
            File.Copy(path, dest, overwrite: true);
            Console.WriteLine($"state.json anterior archivado en {dest}");
        }
    }
}
