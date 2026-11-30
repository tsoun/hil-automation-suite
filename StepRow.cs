namespace HilAutomationSuite
{
    // A row of the Step response table. Only Step takes part in the
    // record's equality, so a row is replaced only when its results
    // change.
    public sealed record StepRow(StepResult Step)
    {
        public string Number => Step.Number.ToString();

        public string Time => Step.Time.ToString("F1");

        public string From => HasFrom ? Step.FromKw.ToString("F1") : "—";

        public string To => Step.ToKw.ToString("F1");

        public string Delta => HasFrom ? Step.DeltaKw.ToString("+0.0;-0.0;0.0") : "—";

        public string T10 => FormatTime(Step.T10, Step.Applicable);

        public string T90 => FormatTime(Step.T90, Step.Applicable);

        public string Settling => FormatTime(Step.Settling, HasData);

        public string OvershootKw => FormatNumber(Step.OvershootKw, "F1");

        public string OvershootPercent => FormatNumber(Step.OvershootPercent, "F1");

        public string MeanError => FormatNumber(Step.MeanErrorKw, "+0.0;-0.0;0.0");

        public string RmsError => FormatNumber(Step.RmsErrorKw, "F1");

        // Drawn gray while running, red once it ended unsettled.
        public bool IsRunning => !Step.IsComplete;

        public bool NotSettled => Step.IsComplete && HasData && Step.Settling == null;

        private bool HasFrom => !double.IsNaN(Step.FromKw);

        private bool HasData => Step.Samples > 0;

        // "…" while the step is still running, "> duration" once it
        // ended without getting there.
        private string FormatTime(double? value, bool applies) =>
            !applies ? "—" :
            value is double v ? v.ToString("F1") :
            Step.IsComplete ? $"> {Step.Duration:F1}" :
            "…";

        private static string FormatNumber(double? value, string format) =>
            value is double v ? v.ToString(format) : "—";
    }
}
