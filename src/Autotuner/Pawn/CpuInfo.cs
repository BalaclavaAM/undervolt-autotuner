// Adapted from G-Helper (seerge/g-helper, GPL-3.0), app/Pawn/CpuInfo.cs.
// AMD vendor detection via CPUID plus a name-based undervolt allowlist.

using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Autotuner.Pawn
{
    public static class CpuInfo
    {
        // Hard floor per CLAUDE.md safety rules: never go below -40.
        public const int MinCpuOffset = -40;
        public const int MaxCpuOffset = 0;

        public static readonly bool IsAMD = DetectAMD();

        private static bool DetectAMD()
        {
            if (!X86Base.IsSupported) return false;
            var (_, ebx, ecx, edx) = X86Base.CpuId(0, 0);

            Span<uint> regs = stackalloc uint[] { (uint)ebx, (uint)edx, (uint)ecx };
            return MemoryMarshal.Cast<uint, byte>(regs).SequenceEqual("AuthenticAMD"u8);
        }

        private const string CpuRegKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";

        private static readonly Lazy<string> _name = new(LoadName, LazyThreadSafetyMode.ExecutionAndPublication);

        public static string Name => _name.Value;

        // Same allowlist G-Helper uses ("Ryzen AI 9" matches the HX 370).
        public static bool IsSupportedUV()
            => Name.Contains("RYZEN AI MAX") ||
               Name.Contains("Ryzen AI 9")   ||
               Name.Contains("Ryzen 9")      ||
               Name.Contains("4900H")        ||
               Name.Contains("4800H")        ||
               Name.Contains("4600H");

        private static string LoadName()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(CpuRegKey);
                return key?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
