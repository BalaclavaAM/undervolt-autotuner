// Adapted from G-Helper (seerge/g-helper, GPL-3.0), app/Pawn/RyzenSmu.cs.
// Trimmed to what Phase 1 needs: SMU probe (codename + version + mailbox state)
// and Curve Optimizer all-core (SetCoAll). Command IDs come from RyzenAdj/UXTU
// as documented in the original file.

using System.Reflection;
using System.Threading;

namespace Autotuner.Pawn
{
    public enum SmuStatus : uint
    {
        OK                = 0x01,
        Failed            = 0xFF,
        UnknownCmd        = 0xFE,
        CmdRejectedPrereq = 0xFD,
        CmdRejectedBusy   = 0xFC,
    }

    // Codenames as reported by the PawnIO RyzenSMU module (ioctl_get_code_name).
    public enum CpuCodeName : uint
    {
        Undefined     = 0xFFFFFFFF,

        // Zen / Zen+
        Colfax        = 0,
        SummitRidge   = 8,
        PinnacleRidge = 9,
        Threadripper  = 4,
        CastlePeak    = 5,
        RavenRidge    = 6,
        RavenRidge2   = 7,
        Picasso       = 2,
        Dali          = 15,

        // Zen 2
        Matisse       = 3,
        Vermeer       = 11,
        Renoir        = 1,
        Lucienne      = 22,
        Cezanne       = 13,
        Vangogh       = 12,
        Milan         = 14,
        Rome          = 20,
        Naples        = 18,

        // Zen 3 / 3+
        Rembrandt     = 10,
        Mendocino     = 25,
        Raphael       = 16,
        DragonRange   = 28,
        Chagall       = 21,
        StormPeak     = 27,

        // Zen 4
        Phoenix       = 23,
        Phoenix2      = 24,
        HawkPoint     = 30,
        GraniteRidge  = 17,
        FireFlight    = 19,
        Genoa         = 26,
        Bergamo       = 37,
        Turin         = 35,
        TurinD        = 36,

        // Zen 5
        StrixPoint    = 31,
        StrixHalo     = 32,
        KrackanPoint  = 33,
        KrackanPoint2 = 34,
        ShimadaPeak   = 38,

        // Other
        Mero          = 29,
    }

    // Groups CpuCodeName values into the families used by SMU command routing.
    public enum CpuFamily
    {
        Unknown,
        Zen1Desktop,
        Raven,
        Renoir,
        Matisse,
        Mobile,       // Vangogh, Rembrandt, Mendocino, Phoenix, Phoenix2, HawkPoint
        Raphael,
        StrixPoint,   // StrixPoint, KrackanPoint, KrackanPoint2
        StrixHalo,
        ShimadaPeak,
    }

    public sealed class RyzenSmuService : IDisposable
    {
        private const int MAILBOX_TIMEOUT_MS = 200;

        private readonly PawnIOWrapper _io = new();
        private bool _init, _disposed;
        private CpuCodeName _cpu;
        private uint _smuVer;
        private readonly Mutex _smuMutex = new Mutex();

        public bool         IsInitialized => _init;
        public CpuCodeName  CpuCodeName   => _cpu;
        public uint         SmuVersion    => _smuVer;
        public CpuFamily    Family        => GetFamily(_cpu);

        public bool Initialize(byte[] moduleData)
        {
            if (_init) return true;
            if (_io.Connect() != PawnIOWrapper.ConnectResult.OK || !_io.LoadModule(moduleData)) return false;

            GetCodeName(out _cpu);
            GetSmuVersion(out _smuVer);
            _init = true;
            return true;
        }

        public bool Initialize(Assembly assembly)
        {
            const string name = "Autotuner.RyzenSMU.bin";
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Embedded resource '{name}' not found.");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return Initialize(ms.ToArray());
        }

        // Probes whether the PawnIO driver is installed without loading the module.
        // Returns false only when the device is genuinely absent (not installed).
        public static bool IsPawnInstalled()
        {
            using var probe = new PawnIOWrapper();
            return probe.Connect() != PawnIOWrapper.ConnectResult.NotInstalled;
        }

        public static PawnIOWrapper.ConnectResult ProbeConnect()
        {
            using var probe = new PawnIOWrapper();
            return probe.Connect();
        }

        public SmuStatus SetCoAll(int value)
        {
            uint v = EncodeCurve(value);
            return Family switch
            {
                // RyzenAdj: _do_adjust(0x55) — MP1 only
                CpuFamily.Renoir                         => SendMp1(0x55, v),
                // RyzenAdj: _do_adjust(0x4C) — MP1 only
                CpuFamily.Mobile or CpuFamily.StrixPoint => SendMp1(0x4C, v),
                // StrixHalo (Ryzen AI MAX): MP1 0x4C preferred; PSMU 0x5D as fallback
                CpuFamily.StrixHalo                      => SendMp1(0x4C, v) is var s && s == SmuStatus.OK ? s : SendPsmu(0x5D, v),
                // RyzenAdj: _do_adjust_psmu(0x07) — PSMU only
                CpuFamily.Raphael                        => SendPsmu(0x07, v),
                _                                        => SmuStatus.Failed,
            };
        }

        public bool GetCodeName(out CpuCodeName codeName)
        {
            codeName = CpuCodeName.Undefined;
            ulong[] result = new ulong[1];
            if (_io.Execute("ioctl_get_code_name", null, result))
            {
                codeName = (CpuCodeName)result[0];
                return true;
            }
            return false;
        }

        public bool GetSmuVersion(out uint version)
        {
            version = 0;
            ulong[] result = new ulong[1];
            if (_io.Execute("ioctl_get_smu_version", null, result))
            {
                version = (uint)result[0];
                return true;
            }
            return false;
        }

        // Read-only view of the MP1 mailbox for the probe command: addresses plus
        // the current RSP register value (non-zero = idle / last status).
        public bool ProbeMp1Mailbox(out uint cmdAddr, out uint rspAddr, out uint argAddr, out uint rspValue)
        {
            rspValue = 0;
            GetMp1Addrs(out cmdAddr, out rspAddr, out argAddr);
            if (cmdAddr == 0) return false;
            return ReadReg(rspAddr, out rspValue);
        }

        public static CpuFamily GetFamily(CpuCodeName cpu) => cpu switch
        {
            CpuCodeName.Colfax
            or CpuCodeName.SummitRidge
            or CpuCodeName.PinnacleRidge
            or CpuCodeName.Threadripper
            or CpuCodeName.CastlePeak    => CpuFamily.Zen1Desktop,

            CpuCodeName.RavenRidge
            or CpuCodeName.RavenRidge2
            or CpuCodeName.Picasso
            or CpuCodeName.Dali          => CpuFamily.Raven,

            CpuCodeName.Renoir
            or CpuCodeName.Lucienne
            or CpuCodeName.Cezanne       => CpuFamily.Renoir,

            CpuCodeName.Matisse
            or CpuCodeName.Vermeer       => CpuFamily.Matisse,

            CpuCodeName.Vangogh
            or CpuCodeName.Rembrandt
            or CpuCodeName.Mendocino
            or CpuCodeName.Phoenix
            or CpuCodeName.Phoenix2
            or CpuCodeName.HawkPoint     => CpuFamily.Mobile,

            CpuCodeName.Raphael
            or CpuCodeName.GraniteRidge
            or CpuCodeName.DragonRange   => CpuFamily.Raphael,

            CpuCodeName.FireFlight       => CpuFamily.Mobile,

            CpuCodeName.StrixPoint
            or CpuCodeName.KrackanPoint
            or CpuCodeName.KrackanPoint2 => CpuFamily.StrixPoint,

            CpuCodeName.StrixHalo        => CpuFamily.StrixHalo,

            CpuCodeName.ShimadaPeak      => CpuFamily.ShimadaPeak,

            _                            => CpuFamily.Unknown,
        };

        // 20-bit two's complement over 2^20: -5 => 0xFFFFB, -30 => 0xFFFE2
        // (matches RyzenAdj --set-coall encoding).
        private static uint EncodeCurve(int steps) => (uint)(0x100000 - (uint)(-steps));

        private bool ReadReg(uint addr, out uint value)
        {
            value = 0;
            ulong[] result = new ulong[1];
            if (_io.Execute("ioctl_read_smu_register", new ulong[] { addr }, result))
            {
                value = (uint)result[0];
                return true;
            }
            return false;
        }

        private bool WriteReg(uint addr, uint value)
            => _io.Execute("ioctl_write_smu_register", new ulong[] { addr, value }, null);

        private bool WaitForMailboxIdle(uint rspAddr)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int spins = 0;
            while (sw.ElapsedMilliseconds < MAILBOX_TIMEOUT_MS)
            {
                if (!ReadReg(rspAddr, out uint value)) return false;
                if (value != 0) return true;

                spins++;
                if (spins > 256) Thread.Sleep(1);
                else if (spins > 32) Thread.Yield();
            }
            return false;
        }

        private SmuStatus SendMp1(uint cmd, uint arg)
        {
            GetMp1Addrs(out uint cmdAddr, out uint rspAddr, out uint argAddr);
            if (cmdAddr == 0) return SmuStatus.Failed;
            return MailboxRaw(cmdAddr, rspAddr, argAddr, cmd, new[] { arg }, out _);
        }

        private SmuStatus SendPsmu(uint cmd, uint arg)
        {
            GetPsmuAddrs(out uint cmdAddr, out uint rspAddr, out uint argAddr);
            if (cmdAddr == 0) return SmuStatus.Failed;
            return MailboxRaw(cmdAddr, rspAddr, argAddr, cmd, new[] { arg }, out _);
        }

        private SmuStatus MailboxRaw(uint cmdAddr, uint rspAddr, uint argAddr, uint cmd, uint[] args, out uint[] response)
        {
            response = new uint[6];

            if (_disposed) return SmuStatus.Failed;
            if (!_smuMutex.WaitOne(5000)) return SmuStatus.Failed;

            try
            {
                if (_disposed) return SmuStatus.Failed;

                if (!WaitForMailboxIdle(rspAddr))
                    return SmuStatus.CmdRejectedBusy;

                if (!WriteReg(rspAddr, 0))
                    return SmuStatus.Failed;

                for (int i = 0; i < 6; i++)
                {
                    uint argValue = (args != null && i < args.Length) ? args[i] : 0;
                    if (!WriteReg(argAddr + (uint)(i * 4), argValue))
                        return SmuStatus.Failed;
                }

                if (!WriteReg(cmdAddr, cmd))
                    return SmuStatus.Failed;

                // Poll for non-zero response (0x00 = still processing).
                uint status = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                int spins = 0;
                while (sw.ElapsedMilliseconds < MAILBOX_TIMEOUT_MS)
                {
                    if (!ReadReg(rspAddr, out status)) return SmuStatus.Failed;
                    if (status != 0) break;

                    spins++;
                    if (spins > 256) Thread.Sleep(1);
                    else if (spins > 32) Thread.Yield();
                }

                if (status == 0) return SmuStatus.Failed;
                if (status != (uint)SmuStatus.OK) return (SmuStatus)status;

                for (int i = 0; i < 6; i++)
                    if (!ReadReg(argAddr + (uint)(i * 4), out response[i]))
                        return SmuStatus.Failed;

                return SmuStatus.OK;
            }
            finally
            {
                _smuMutex.ReleaseMutex();
            }
        }

        private void GetMp1Addrs(out uint cmd, out uint rsp, out uint arg)
        {
            switch (Family)
            {
                case CpuFamily.Zen1Desktop:
                    cmd = 0x03B10528; rsp = 0x03B10564; arg = 0x03B10598; return;

                case CpuFamily.Raven:
                case CpuFamily.Renoir:
                    cmd = 0x03B10528; rsp = 0x03B10564; arg = 0x03B10998; return;

                case CpuFamily.Mobile:
                    cmd = 0x03B10528; rsp = 0x03B10578; arg = 0x03B10998; return;

                case CpuFamily.StrixPoint:
                case CpuFamily.StrixHalo:
                    cmd = 0x03B10928; rsp = 0x03B10978; arg = 0x03B10998; return;

                case CpuFamily.Matisse:
                case CpuFamily.Raphael:
                    cmd = 0x03B10530; rsp = 0x03B1057C; arg = 0x03B109C4; return;

                default:
                    cmd = 0; rsp = 0; arg = 0; return;
            }
        }

        private void GetPsmuAddrs(out uint cmd, out uint rsp, out uint arg)
        {
            switch (Family)
            {
                case CpuFamily.Zen1Desktop:
                    cmd = 0x03B1051C; rsp = 0x03B10568; arg = 0x03B10590; return;

                case CpuFamily.Matisse:
                case CpuFamily.Raphael:
                    cmd = 0x03B10524; rsp = 0x03B10570; arg = 0x03B10A40; return;

                case CpuFamily.Raven:
                case CpuFamily.Renoir:
                case CpuFamily.Mobile:
                case CpuFamily.StrixPoint:
                case CpuFamily.StrixHalo:
                    cmd = 0x03B10A20; rsp = 0x03B10A80; arg = 0x03B10A88; return;

                case CpuFamily.ShimadaPeak:
                    cmd = 0x03B10924; rsp = 0x03B10970; arg = 0x03B10A40; return;

                default:
                    cmd = 0; rsp = 0; arg = 0; return;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _io.Dispose();
            _smuMutex.Dispose();
            _disposed = true;
        }
    }
}
