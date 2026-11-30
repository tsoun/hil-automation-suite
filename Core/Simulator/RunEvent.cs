using System.Globalization;
using System.IO;
using System.Text;

namespace HilAutomationSuite
{
    // What happened to one simulator action. Times are on the run
    // clock, the same axis as time_s in the run CSV.
    public sealed record RunEvent(
        int Number,
        int? Line,
        string Source,           // "scenario" or "restore"
        string Action,           // e.g. "fault meter 504u3 NoAnswer"
        string Request,          // e.g. "POST /fault {...}"
        double? ScheduledS,      // null for restore actions
        double SentS,            // when the request was started
        double CompletedS,       // when the answer (or the failure) came
        DateTime SentTime,       // wall clock of SentS
        int? HttpStatus,         // null: no answer
        bool Success,
        string Result)
    {
        public const string ScenarioSource = "scenario";
        public const string RestoreSource = "restore";

        // How late the request went out compared to the schedule.
        public double? LatenessS => SentS - ScheduledS;
    }

    // The events file that goes with a run CSV: <name>_events.csv next
    // to <name>.csv. A separate file, so the columns of the run CSV
    // stay as they are.
    public static class EventCsv
    {
        public const string Header =
            "event,source,line,action,scheduled_s,sent_s,sent_timestamp," +
            "completed_s,http_status,ok,request,result";

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string SidecarPath(string runCsvPath) =>
            Path.Combine(
                Path.GetDirectoryName(runCsvPath) ?? "",
                Path.GetFileNameWithoutExtension(runCsvPath) + "_events.csv");

        public static string Row(RunEvent e) =>
            string.Join(
                ",",
                e.Number.ToString(Inv),
                e.Source,
                e.Line?.ToString(Inv) ?? "",
                Quote(e.Action),
                e.ScheduledS?.ToString("F3", Inv) ?? "",
                e.SentS.ToString("F3", Inv),
                e.SentTime.ToString("yyyy-MM-dd HH:mm:ss.fff", Inv),
                e.CompletedS.ToString("F3", Inv),
                e.HttpStatus?.ToString(Inv) ?? "",
                e.Success ? "1" : "0",
                Quote(e.Request),
                Quote(e.Result));

        // Empty list when there is no events file.
        public static List<RunEvent> LoadFor(string runCsvPath)
        {
            string path = SidecarPath(runCsvPath);

            var events = new List<RunEvent>();

            if (!File.Exists(path))
                return events;

            using var reader = new StreamReader(path);

            string? header = reader.ReadLine();

            if (header == null || header.Trim() != Header)
                throw new FormatException($"{Path.GetFileName(path)}: unexpected header.");

            int lineNumber = 1;

            while (reader.ReadLine() is string line)
            {
                lineNumber++;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                List<string> f = Split(line);

                if (f.Count != 12)
                {
                    throw new FormatException(
                        $"{Path.GetFileName(path)} line {lineNumber}: expected 12 columns.");
                }

                events.Add(new RunEvent(
                    int.Parse(f[0], Inv),
                    f[2].Length > 0 ? int.Parse(f[2], Inv) : null,
                    f[1],
                    f[3],
                    f[10],
                    f[4].Length > 0 ? double.Parse(f[4], Inv) : null,
                    double.Parse(f[5], Inv),
                    double.Parse(f[7], Inv),
                    DateTime.ParseExact(f[6], "yyyy-MM-dd HH:mm:ss.fff", Inv),
                    f[8].Length > 0 ? int.Parse(f[8], Inv) : null,
                    f[9] == "1",
                    f[11]));
            }

            return events;
        }

        // Always quoted when needed, so JSON bodies (commas, quotes)
        // survive a round trip.
        private static string Quote(string text) =>
            text.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
                ? "\"" + text.Replace("\"", "\"\"").ReplaceLineEndings(" ") + "\""
                : text;

        private static List<string> Split(string line)
        {
            var fields = new List<string>();
            var field = new StringBuilder();

            bool quoted = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];

                if (quoted)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else if (c == '"')
                    {
                        quoted = false;
                    }
                    else
                    {
                        field.Append(c);
                    }
                }
                else if (c == '"')
                {
                    quoted = true;
                }
                else if (c == ',')
                {
                    fields.Add(field.ToString());
                    field.Clear();
                }
                else
                {
                    field.Append(c);
                }
            }

            fields.Add(field.ToString());

            return fields;
        }
    }

    // Appends events to the events file as they happen. Safe to call
    // from any thread.
    public sealed class EventCsvWriter : IDisposable
    {
        private readonly object _lock = new();
        private StreamWriter? _writer;

        public EventCsvWriter(string path)
        {
            Path = path;

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);

            // FileShare.Read, so the file can be looked at during the run.
            _writer = new StreamWriter(
                new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read));

            _writer.WriteLine(EventCsv.Header);
            _writer.Flush();
        }

        public string Path { get; }

        public void Append(RunEvent runEvent)
        {
            lock (_lock)
            {
                if (_writer == null)
                    return;

                try
                {
                    _writer.WriteLine(EventCsv.Row(runEvent));
                    _writer.Flush();
                }
                catch (IOException ex)
                {
                    Log.Error($"Could not write {Path}: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _writer?.Dispose();
                _writer = null;
            }
        }
    }
}
