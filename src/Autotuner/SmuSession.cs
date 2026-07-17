using System.Reflection;
using Autotuner.Pawn;

namespace Autotuner
{
    public static class SmuSession
    {
        // Inicializa PawnIO + módulo RyzenSMU y aplica el gate de familia:
        // esta herramienta es exclusivamente para Strix Point (G14 2025 / HX 370).
        public static bool TryInit(RyzenSmuService smu)
        {
            Console.WriteLine("Inicializando PawnIO + módulo RyzenSMU:");
            if (!smu.Initialize(Assembly.GetExecutingAssembly()))
            {
                Console.WriteLine("  [FALLO] No se pudo conectar a PawnIO o cargar el módulo RyzenSMU.bin.");
                return false;
            }

            Console.WriteLine($"  Codename SMU:  {smu.CpuCodeName} (familia {smu.Family})");
            Console.WriteLine($"  Versión SMU:   0x{smu.SmuVersion:X8} ({FormatVersion(smu.SmuVersion)})");

            if (smu.Family != CpuFamily.StrixPoint)
            {
                Console.WriteLine($"  [FALLO] Familia {smu.Family} no es StrixPoint — solo se soporta el G14 2025 (Ryzen AI 9 HX 370). Abortando.");
                return false;
            }
            Console.WriteLine("  [OK] Familia StrixPoint confirmada.");
            return true;
        }

        public static string FormatVersion(uint v)
            => $"{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";
    }
}
