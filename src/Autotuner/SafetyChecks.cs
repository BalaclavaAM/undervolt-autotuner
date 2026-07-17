using System.Runtime.InteropServices;
using System.Security.Principal;
using Autotuner.Pawn;

namespace Autotuner
{
    public static class SafetyChecks
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;        // 0 = battery, 1 = AC, 255 = unknown
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int  BatteryLifeTime;
            public int  BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint  dwLength;
            public uint  dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        public static (ulong AvailBytes, ulong TotalBytes)? PhysicalMemory()
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref status)) return null;
            return (status.ullAvailPhys, status.ullTotalPhys);
        }

        public static bool IsAdministrator()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        public static bool IsOnAcPower()
        {
            if (!GetSystemPowerStatus(out var status)) return false;
            return status.ACLineStatus == 1;
        }

        // Runs the non-negotiable preflight checks from CLAUDE.md: elevation,
        // AC power, PawnIO driver reachable. Prints each result; returns false
        // if any check fails.
        public static bool RunPreflight()
        {
            bool ok = true;

            bool admin = IsAdministrator();
            Print("Proceso elevado (admin)", admin, admin ? null : "ejecuta este comando desde una terminal como administrador");
            ok &= admin;

            bool ac = IsOnAcPower();
            Print("Equipo conectado a AC", ac, ac ? null : "conecta el cargador antes de tocar el SMU");
            ok &= ac;

            var pawn = RyzenSmuService.ProbeConnect();
            bool pawnOk = pawn == PawnIOWrapper.ConnectResult.OK;
            string? pawnHint = pawn switch
            {
                PawnIOWrapper.ConnectResult.OK           => null,
                PawnIOWrapper.ConnectResult.NotInstalled => "PawnIO no está instalado — descárgalo de https://pawnio.eu/ e instálalo",
                PawnIOWrapper.ConnectResult.AccessDenied => "PawnIO presente pero acceso denegado — falta elevación",
                _                                        => "error inesperado abriendo \\\\?\\GLOBALROOT\\Device\\PawnIO",
            };
            Print("Driver PawnIO accesible", pawnOk, pawnHint);
            ok &= pawnOk;

            bool amd = CpuInfo.IsAMD;
            Print($"CPU AMD ({CpuInfo.Name})", amd, amd ? null : "este equipo no tiene CPU AMD");
            ok &= amd;

            bool uv = CpuInfo.IsSupportedUV();
            Print("CPU en allowlist de undervolt", uv, uv ? null : "el nombre del CPU no está en la allowlist de G-Helper");
            ok &= uv;

            return ok;
        }

        private static void Print(string label, bool ok, string? hint)
        {
            Console.WriteLine($"  [{(ok ? "OK" : "FALLO")}] {label}{(hint is null ? "" : $" — {hint}")}");
        }
    }
}
