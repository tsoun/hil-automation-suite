using System.Globalization;
using System.IO;

namespace HilAutomationSuite
{
    // CSV format of a run: one row per output sample. The setpoint
    // column is a zero-order hold: each row carries the last setpoint
    // sent at or before that time, and setpoint_sent_s when it was
    // sent, so step times survive a save and load exactly.
    public static class RunCsv
    {
        public const string Header =
            "timestamp,time_s,setpoint_kW,output_kW,setpoint_sent_s";

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Also reads files from before setpoint_sent_s was added. For
        // those a step is where the setpoint value changes, so its
        // time is only known to within one sample.
        public static RunData Load(string path)
        {
            using var reader = new StreamReader(path);

            string header = reader.ReadLine()
                ?? throw new FormatException("The file is empty.");

            string[] columns = header
                .Split(',')
                .Select(c => c.Trim())
                .ToArray();

            int timeColumn = RequiredColumn(columns, "time_s");
            int setpointColumn = RequiredColumn(columns, "setpoint_kW");
            int outputColumn = RequiredColumn(columns, "output_kW");
            int sentColumn = Array.IndexOf(columns, "setpoint_sent_s");
            int timestampColumn = Array.IndexOf(columns, "timestamp");

            string name = Path.GetFileNameWithoutExtension(path);

            RunData? run = null;

            double lastTime = double.NegativeInfinity;
            double? lastSetpoint = null;
            double? lastSent = null;

            int lineNumber = 1;

            while (reader.ReadLine() is string line)
            {
                lineNumber++;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                string[] parts = line.Split(',');

                if (parts.Length < columns.Length)
                {
                    throw new FormatException(
                        $"Line {lineNumber}: expected {columns.Length} columns.");
                }

                double time =
                    ParseNumber(parts[timeColumn], lineNumber, "time_s")
                    ?? throw new FormatException($"Line {lineNumber}: time_s is empty.");

                if (time < lastTime)
                {
                    throw new FormatException(
                        $"Line {lineNumber}: time_s goes backwards.");
                }

                lastTime = time;

                run ??= new RunData(
                    name,
                    StartTime(parts, timestampColumn, time, path));

                if (ParseNumber(parts[setpointColumn], lineNumber, "setpoint_kW")
                    is double setpoint)
                {
                    double? sent = sentColumn >= 0
                        ? ParseNumber(parts[sentColumn], lineNumber, "setpoint_sent_s")
                        : null;

                    bool isNew = sent is double s
                        ? s != lastSent
                        : setpoint != lastSetpoint;

                    if (isNew)
                    {
                        run.SetpointTime.Add(sent ?? time);
                        run.SetpointValues.Add(setpoint);
                    }

                    lastSetpoint = setpoint;
                    lastSent = sent;
                }

                if (ParseNumber(parts[outputColumn], lineNumber, "output_kW")
                    is double output)
                {
                    run.OutputTime.Add(time);
                    run.OutputValues.Add(output);
                }
            }

            if (run == null)
                throw new FormatException("The file has no data rows.");

            run.EndTime = lastTime;

            LoadEvents(run, path);

            return run;
        }

        // The events file next to the CSV, if there is one. A damaged
        // events file must not make the run unreadable.
        private static void LoadEvents(
            RunData run,
            string path)
        {
            try
            {
                run.Events.AddRange(EventCsv.LoadFor(path));
            }
            catch (Exception ex) when (ex is FormatException or IOException or OverflowException)
            {
                Log.Warning($"Events of {Path.GetFileName(path)} not loaded: {ex.Message}");
            }
        }

        private static int RequiredColumn(
            string[] columns,
            string name)
        {
            int index = Array.IndexOf(columns, name);

            if (index < 0)
                throw new FormatException($"Column \"{name}\" is missing.");

            return index;
        }

        private static double? ParseNumber(
            string text,
            int lineNumber,
            string column)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            if (!double.TryParse(text, NumberStyles.Float, Inv, out double value))
            {
                throw new FormatException(
                    $"Line {lineNumber}: {column} is not a number.");
            }

            return value;
        }

        // Taken from the first row's timestamp, or the file date for
        // files without one.
        private static DateTime StartTime(
            string[] parts,
            int timestampColumn,
            double time,
            string path)
        {
            if (timestampColumn >= 0 &&
                DateTime.TryParseExact(
                    parts[timestampColumn],
                    "yyyy-MM-dd HH:mm:ss.fff",
                    Inv,
                    DateTimeStyles.None,
                    out DateTime timestamp))
            {
                return timestamp.AddSeconds(-time);
            }

            return File.GetCreationTime(path);
        }
    }

    // Writes a run as CSV rows. Keeps its position, so calling it
    // again on a growing run only writes the rows for new samples.
    public class RunCsvWriter
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private int _setpoint;
        private int _output;

        public void WriteNewRows(
            RunData run,
            TextWriter writer)
        {
            while (_output < run.OutputTime.Count)
            {
                double time = run.OutputTime[_output];

                while (_setpoint < run.SetpointTime.Count &&
                       run.SetpointTime[_setpoint] <= time)
                {
                    _setpoint++;
                }

                string setpoint = "";
                string sent = "";

                if (_setpoint > 0)
                {
                    setpoint = run.SetpointValues[_setpoint - 1].ToString("F3", Inv);
                    sent = run.SetpointTime[_setpoint - 1].ToString("F3", Inv);
                }

                writer.WriteLine(string.Join(
                    ",",
                    run.StartTime.AddSeconds(time).ToString("yyyy-MM-dd HH:mm:ss.fff", Inv),
                    time.ToString("F3", Inv),
                    setpoint,
                    run.OutputValues[_output].ToString("F3", Inv),
                    sent));

                _output++;
            }
        }
    }
}
