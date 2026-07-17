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
    // máximos/promedios. Incluye el guard térmico de CLAUDE.md: si Tctl supera
    // el umbral dispara onOverTemp (el caller aborta el benchmark).
    public sealed class TelemetrySampler : IDisposable
    {
        public const float DefaultTempAbortC = 95f;

        private readonly HardwareMonitor _monitor;
        private readonly TimeSpan _interval;
        private readonly float _tempAbortC;
        private readonly Action<float>? _onOverTemp;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();

        private Task? _task;
        private int _samples;
        private float _maxTctl = float.MinValue, _maxPower = float.MinValue, _maxClock = float.MinValue;
        private double _powerSum;
        private int _powerSamples;
        private bool _overTempFired;

        public bool OverTempTriggered { get; private set; }

        public TelemetrySampler(HardwareMonitor monitor, TimeSpan? interval = null,
                                float tempAbortC = DefaultTempAbortC, Action<float>? onOverTemp = null)
        {
            _monitor = monitor;
            _interval = interval ?? TimeSpan.FromSeconds(1);
            _tempAbortC = tempAbortC;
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
                if (s.TctlTemp is float t)
                {
                    _maxTctl = Math.Max(_maxTctl, t);
                    if (t > _tempAbortC && !_overTempFired)
                    {
                        _overTempFired = true;
                        OverTempTriggered = true;
                        _onOverTemp?.Invoke(t);
                    }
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
