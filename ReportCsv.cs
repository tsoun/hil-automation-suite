using System.Globalization;
using System.IO;

namespace HilAutomationSuite
{
    // CSV exports of the step analysis. Empty cells mean "not
    // reached" or "not applicable", see StepAnalysis.Definitions.
    public static class ReportCsv
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static void WriteSteps(
            TextWriter writer,
            IEnumerable<StepResult> steps,
            double toleranceKw)
        {
            writer.WriteLine(
                "step,time_s,duration_s,from_kW,to_kW,delta_kW," +
                "t10_s,t90_s,settling_s,overshoot_kW,overshoot_pct," +
                "mean_error_kW,rms_error_kW,complete,tolerance_kW");

            foreach (StepResult step in steps)
            {
                bool hasFrom = !double.IsNaN(step.FromKw);

                writer.WriteLine(string.Join(
                    ",",
                    step.Number.ToString(Inv),
                    Number(step.Time),
                    Number(step.Duration),
                    hasFrom ? Number(step.FromKw) : "",
                    Number(step.ToKw),
                    hasFrom ? Number(step.DeltaKw) : "",
                    Number(step.T10),
                    Number(step.T90),
                    Number(step.Settling),
                    Number(step.OvershootKw),
                    Number(step.OvershootPercent),
                    Number(step.MeanErrorKw),
                    Number(step.RmsErrorKw),
                    step.IsComplete ? "1" : "0",
                    Number(toleranceKw)));
            }
        }

        public static void WriteRunSummaries(
            TextWriter writer,
            IEnumerable<RunEntry> runs,
            double toleranceKw)
        {
            writer.WriteLine(
                "run,start,duration_s,steps,t10_mean_s,t90_mean_s," +
                "t90_max_s,settling_mean_s,settling_max_s," +
                "not_settled,overshoot_max_pct,rms_error_kW,tolerance_kW");

            foreach (RunEntry entry in runs)
            {
                RunSummary summary = entry.Summary;

                writer.WriteLine(string.Join(
                    ",",
                    Text(entry.FileStem),
                    entry.Run.StartTime.ToString("yyyy-MM-dd HH:mm:ss", Inv),
                    Number(entry.Run.EndTime),
                    summary.Steps.ToString(Inv),
                    Number(summary.T10Mean),
                    Number(summary.T90Mean),
                    Number(summary.T90Max),
                    Number(summary.SettlingMean),
                    Number(summary.SettlingMax),
                    summary.NotSettled.ToString(Inv),
                    Number(summary.OvershootMaxPercent),
                    Number(summary.RmsErrorKw),
                    Number(toleranceKw)));
            }
        }

        private static string Number(double? value) =>
            value?.ToString("0.###", Inv) ?? "";

        private static string Text(string text) =>
            text.Contains(',') || text.Contains('"')
                ? $"\"{text.Replace("\"", "\"\"")}\""
                : text;
    }
}
