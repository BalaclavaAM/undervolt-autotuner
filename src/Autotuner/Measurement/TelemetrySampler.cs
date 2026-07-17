using System.Diagnostics;
using Autotuner.Telemetry;

namespace Autotuner.Measurement
{
    public sealed record TelemetryAggregate(
        int Samples,
        float? MaxTctl,
        float? MaxPower,
        float? AvgPower,
        float? MaxClock);

    // Muestrea LibreHardwareMonitor en background durante el benchmark y agrega
    // máximos/promedios. Guard térmico (recalibrado 2026-07-17: el umbral original
    // de 95 °C instantáneo abortaba corridas sanas en stock, porque Strix Point
    // boostea a 95-96 °C por diseño antes de que respondan los ventiladores):
    //  - Tctl >= 100 °C (Tjmax) en cualquier muestra -> aborto inmediato
    //  - Tctl >= 97 °C sostenido 10 s -> aborto (estacionario pegado al límite)
    public sealed class TelemetrySampler : IDisposable
    {
        public const float HardTempAbortC     = 100f;
        public const float SustainedTempC     = 97f;
        public const int   SustainedSeconds   = 10;

        private readonly HardwareMonitor _monitor;
        private readonly TimeSpan _interval;
        private readonly Action<float, string>? _onOverTemp;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();

        private Task? _task;
        private int _samples;
        private float _maxTctl = float.MinValue, _maxPower = float.MinValue, _maxClock = float.MinValue;
        private double _powerSum;
        private int _powerSamples;
        private bool _overTempFired;
        private Stopwatch? _sustainedOver;

        public bool OverTempTriggered { get; private set; }
        public CpuSnapshot? Latest { get; private set; }

        public TelemetrySampler(HardwareMonitor monitor, TimeSpan? interval = null,
                                Action<float, string>? onOverTemp = null)
        {
            _monitor = monitor;
            _interval = interval ?? TimeSpan.FromSeconds(1);
            _onOverTemp = onOverTemp;
        }

        public void Start()
        {
            _task = Task.Run(() =>
            {
                while (!_cts.Token.IsCancellationRequested)
                {
                    Sample();
                    if (_cts.Token.WaitHandle.WaitOne(_interval)) break;
                }
            });
        }

        private void Sample()
        {
            CpuSnapshot s;
            try { s = _monitor.TakeSnapshot(); }
            catch { return; }

            lock (_lock)
            {
                _samples++;
                Latest = s;
                if (s.TctlTemp is float t)
                {
                    _maxTctl = Math.Max(_maxTctl, t);
                    CheckThermalGuard(t);
                }
                if (s.PackagePower is float p)
                {
                    _maxPower = Math.Max(_maxPower, p);
                    _powerSum += p;
                    _powerSamples++;
                }
                if (s.MaxCoreClock is float c) _maxClock = Math.Max(_maxClock, c);
            }
        }

        private void CheckThermalGuard(float t)
        {
            if (_overTempFired) return;

            if (t >= HardTempAbortC)
            {
                Fire(t, $"Tctl {t:F1} °C >= {HardTempAbortC} °C (Tjmax)");
                return;
            }

            if (t >= SustainedTempC)
            {
                _sustainedOver ??= Stopwatch.StartNew();
                if (_sustainedOver.Elapsed.TotalSeconds >= SustainedSeconds)
                    Fire(t, $"Tctl >= {SustainedTempC} °C sostenido {SustainedSeconds} s (actual {t:F1} °C)");
            }
            else
            {
                _sustainedOver = null;
            }
        }

        private void Fire(float t, string reason)
        {
            _overTempFired = true;
            OverTempTriggered = true;
            _onOverTemp?.Invoke(t, reason);
        }

        public TelemetryAggregate Stop()
        {
            _cts.Cancel();
            try { _task?.Wait(TimeSpan.FromSeconds(5)); } catch { }

            lock (_lock)
            {
                return new TelemetryAggregate(
                    _samples,
                    _maxTctl > float.MinValue ? _maxTctl : null,
                    _maxPower > float.MinValue ? _maxPower : null,
                    _powerSamples > 0 ? (float)(_powerSum / _powerSamples) : null,
                    _maxClock > float.MinValue ? _maxClock : null);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }
}
