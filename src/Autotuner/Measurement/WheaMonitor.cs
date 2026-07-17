using System.Diagnostics.Eventing.Reader;

namespace Autotuner.Measurement
{
    public sealed record WheaEvent(DateTime Time, int Id, string Level, string Description);

    // Lee el log System filtrando el provider Microsoft-Windows-WHEA-Logger
    // (mismo criterio que CoreCycler: niveles 2=Error y 3=Warning).
    // El evento ID 19 (corrected machine check) es la señal temprana de un
    // offset inestable aunque no haya crash.
    public static class WheaMonitor
    {
        public static List<WheaEvent> GetEventsSince(DateTime localTime)
        {
            string since = localTime.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            string xpath =
                "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] " +
                $"and (Level=2 or Level=3) and TimeCreated[@SystemTime>='{since}']]]";

            var events = new List<WheaEvent>();
            var query = new EventLogQuery("System", PathType.LogName, xpath);
            using var reader = new EventLogReader(query);

            for (EventRecord? record = reader.ReadEvent(); record != null; record = reader.ReadEvent())
            {
                using (record)
                {
                    string level = record.Level switch { 2 => "Error", 3 => "Warning", _ => $"Level{record.Level}" };
                    string desc;
                    try { desc = record.FormatDescription()?.Split('\n')[0].Trim() ?? ""; }
                    catch { desc = ""; }
                    events.Add(new WheaEvent(record.TimeCreated ?? DateTime.MinValue, record.Id, level, desc));
                }
            }
            return events;
        }
    }
}
