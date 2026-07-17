// undervolt-autotuner — Fase 1: spike de control PawnIO/SMU.
// Comandos: probe (solo lectura), set --offset N, reset.

using System.Reflection;
using Autotuner;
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
    _                        => Commands.Usage(),
};

static class Commands
{
    public static int Usage()
    {
        Console.WriteLine("undervolt-autotuner — Fase 1 (spike de control)");
        Console.WriteLine();
        Console.WriteLine("Uso:");
        Console.WriteLine("  autotuner probe                      Valida PawnIO + SMU (solo lectura)");
        Console.WriteLine("  autotuner set --offset <N> [--yes]   Aplica Curve Optimizer all-core (N entre -40 y 0)");
        Console.WriteLine("  autotuner reset                      Restaura Curve Optimizer a 0");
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
        Console.WriteLine("la confirmación fuerte llega midiendo bajo carga (Fase 2). 'autotuner reset' lo revierte, o un reboot.");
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
}
