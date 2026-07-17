namespace Autotuner.Logging
{
    // Log a archivo con timestamps (logs/run-YYYYMMDD-HHmmss.log): tras un crash,
    // el log es la única evidencia de qué pasó.
    public sealed class RunLogger : IDisposable
    {
        private readonly StreamWriter _writer;
        private bool _disposed;

        public string FilePath { get; }

        public RunLogger(string logsDir)
        {
            Directory.CreateDirectory(logsDir);
            FilePath = Path.Combine(logsDir, $"run-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            _writer = new StreamWriter(FilePath, append: false) { AutoFlush = true };
        }

        public void Log(string message)
        {
            if (_disposed) return;
            lock (_writer) _writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}");
        }

        public void LogAndPrint(string message)
        {
            Console.WriteLine(message);
            Log(message);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _writer.Dispose();
        }
    }
}
