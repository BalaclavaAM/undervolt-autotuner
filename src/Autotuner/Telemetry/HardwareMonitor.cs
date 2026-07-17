using LibreHardwareMonitor.Hardware;

namespace Autotuner.Telemetry
{
    public sealed record CpuSnapshot(
        DateTime Timestamp,
        float? TctlTemp,
        float? PackagePower,
        float? MaxCoreClock,
        float? MaxCoreVoltage,
        float? AvgCoreVoltage);

    // Thin wrapper over LibreHardwareMonitorLib limited to CPU sensors.
    // Requires elevation (the lib loads its own ring0 access for MSRs).
    public sealed class HardwareMonitor : IDisposable
    {
        private readonly Computer _computer;
        private bool _disposed;

        public HardwareMonitor()
        {
            _computer = new Computer { IsCpuEnabled = true };
            _computer.Open();
        }

        public CpuSnapshot TakeSnapshot()
        {
            float? tctl = null, power = null;
            float maxClock = 0, maxVolt = 0, voltSum = 0;
            int voltCount = 0;

            foreach (var hw in _computer.Hardware)
            {
                if (hw.HardwareType != HardwareType.Cpu) continue;
                hw.Update();

                foreach (var sensor in hw.Sensors)
                {
                    if (sensor.Value is not float value) continue;

                    switch (sensor.SensorType)
                    {
                        case SensorType.Temperature when sensor.Name.Contains("Tctl"):
                            tctl = value;
                            break;
                        case SensorType.Power when sensor.Name.Contains("Package"):
                            power = value;
                            break;
                        case SensorType.Clock when sensor.Name.StartsWith("Core"):
                            maxClock = Math.Max(maxClock, value);
                            break;
                        case SensorType.Voltage when sensor.Name.Contains("VID") || sensor.Name.StartsWith("Core"):
                            maxVolt = Math.Max(maxVolt, value);
                            voltSum += value;
                            voltCount++;
                            break;
                    }
                }
            }

            return new CpuSnapshot(
                DateTime.Now,
                tctl,
                power,
                maxClock > 0 ? maxClock : null,
                voltCount > 0 ? maxVolt : null,
                voltCount > 0 ? voltSum / voltCount : null);
        }

        public static void PrintSnapshot(string label, CpuSnapshot s)
        {
            Console.WriteLine($"  {label}:");
            Console.WriteLine($"    Temp (Tctl):       {Fmt(s.TctlTemp, "°C")}");
            Console.WriteLine($"    Potencia (pkg):    {Fmt(s.PackagePower, "W")}");
            Console.WriteLine($"    Clock máx core:    {Fmt(s.MaxCoreClock, "MHz")}");
            Console.WriteLine($"    VID máx / prom:    {Fmt(s.MaxCoreVoltage, "V")} / {Fmt(s.AvgCoreVoltage, "V")}");
        }

        private static string Fmt(float? v, string unit)
            => v is float f ? $"{f:F2} {unit}" : "n/d";

        public void Dispose()
        {
            if (_disposed) return;
            _computer.Close();
            _disposed = true;
        }
    }
}
