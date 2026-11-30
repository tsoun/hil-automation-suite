using System.Globalization;
using System.IO;
using System.Text.Json;

namespace HilAutomationSuite
{
    // One limit that every evaluated step has to meet, e.g.
    // { "metric": "meanErrorKw", "abs": true, "op": "<", "limit": 1.0 }.
    public sealed class CriteriaRule
    {
        public string Id { get; set; } = "";

        public string Metric { get; set; } = "";

        // "<", "<=", ">" or ">="; the value is compared to the limit.
        public string Op { get; set; } = "<";

        public double Limit { get; set; }

        // Compare the absolute value (for signed errors).
        public bool Abs { get; set; }

        public string Description { get; set; } = "";
    }

    // The pass / fail criteria of a test, loaded from a JSON file. The
    // step values come from StepAnalysis, so they mean exactly what the
    // Step response tab shows (mean error and sigma over the last 25 %
    // of the step, overshoot over the whole step).
    public sealed class RunCriteria
    {
        public static readonly string[] Metrics =
        {
            "meanErrorKw", "stdDevKw", "rmsErrorKw",
            "overshootKw", "overshootPercent",
            "t10Seconds", "t90Seconds", "settlingSeconds",
        };

        private static readonly string[] Operators = { "<", "<=", ">", ">=" };

        public string Name { get; set; } = "";

        public string Description { get; set; } = "";

        // The band of the settling time, and the size below which a step
        // is too small for t10, t90 and overshoot. Same as the tolerance
        // of the GUI. The command line can override it.
        public double? ToleranceKw { get; set; }

        // The run must have at least this many setpoint steps.
        public int MinSteps { get; set; }

        // Steps to leave out at the start.
        public int SkipSteps { get; set; }

        public List<CriteriaRule> Rules { get; set; } = new();

        public static RunCriteria Load(string path)
        {
            RunCriteria criteria;

            try
            {
                criteria = JsonSerializer.Deserialize<RunCriteria>(
                    File.ReadAllText(path),
                    new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        ReadCommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    })
                    ?? throw new CriteriaException("the file is empty");
            }
            catch (JsonException ex)
            {
                throw new CriteriaException(
                    $"{path}: not valid criteria JSON: {ex.Message}");
            }

            criteria.Validate(path);

            return criteria;
        }

        private void Validate(string path)
        {
            if (Rules.Count == 0 && MinSteps == 0)
                throw new CriteriaException($"{path}: no rules and no minSteps.");

            if (SkipSteps < 0 || MinSteps < 0)
                throw new CriteriaException($"{path}: skipSteps and minSteps can not be negative.");

            if (ToleranceKw is double tolerance && !(tolerance >= 0))
                throw new CriteriaException($"{path}: toleranceKw must be 0 or more.");

            for (int i = 0; i < Rules.Count; i++)
            {
                CriteriaRule rule = Rules[i];

                if (!Metrics.Contains(rule.Metric))
                {
                    throw new CriteriaException(
                        $"{path}: rule {i + 1}: unknown metric \"{rule.Metric}\". " +
                        $"Metrics: {string.Join(", ", Metrics)}.");
                }

                if (!Operators.Contains(rule.Op))
                {
                    throw new CriteriaException(
                        $"{path}: rule {i + 1}: operator must be one of < <= > >=, " +
                        $"not \"{rule.Op}\".");
                }

                if (double.IsNaN(rule.Limit) || double.IsInfinity(rule.Limit))
                    throw new CriteriaException($"{path}: rule {i + 1}: limit is not a number.");

                if (rule.Id.Length == 0)
                    rule.Id = $"{rule.Metric}{(rule.Abs ? "_abs" : "")}";
            }
        }

        public CriteriaResult Evaluate(IReadOnlyList<StepResult> allSteps)
        {
            var problems = new List<string>();
            var checks = new List<RuleCheck>();

            List<StepResult> steps = allSteps.Skip(SkipSteps).ToList();

            if (steps.Count < MinSteps)
            {
                problems.Add(
                    $"The run has {steps.Count} evaluated steps, at least {MinSteps} are required.");
            }

            foreach (StepResult step in steps)
            {
                foreach (CriteriaRule rule in Rules)
                    checks.Add(Check(step, rule));
            }

            bool passed = problems.Count == 0 && checks.All(c => c.Passed);

            return new CriteriaResult(Name, passed, steps.Count, checks, problems);
        }

        private static RuleCheck Check(StepResult step, CriteriaRule rule)
        {
            (double? value, string? unavailable, bool required) = Read(step, rule.Metric);

            string op = rule.Op;

            if (value is not double raw)
            {
                // A metric that does not apply to the step (a change within
                // the tolerance has no overshoot) is not a failure; one that
                // was expected but is missing (never settled) is.
                return new RuleCheck(
                    step.Number, rule.Id, rule.Metric, null, op, rule.Limit,
                    !required, unavailable ?? "no value");
            }

            double compared = rule.Abs ? Math.Abs(raw) : raw;

            bool ok = op switch
            {
                "<" => compared < rule.Limit,
                "<=" => compared <= rule.Limit,
                ">" => compared > rule.Limit,
                _ => compared >= rule.Limit,
            };

            return new RuleCheck(step.Number, rule.Id, rule.Metric, compared, op, rule.Limit, ok, "");
        }

        // required: true when a missing value is a failure.
        private static (double? Value, string? Unavailable, bool Required) Read(
            StepResult step,
            string metric)
        {
            if (step.Samples == 0)
                return (null, "no output samples in the step", true);

            switch (metric)
            {
                case "meanErrorKw":
                    return (step.MeanErrorKw, "no samples", true);

                case "rmsErrorKw":
                    return (step.RmsErrorKw, "no samples", true);

                case "stdDevKw":
                    return (step.StdDevKw, "fewer than 2 samples in the last 25 % of the step", true);

                case "settlingSeconds":
                    return (step.Settling, "the output did not settle within the tolerance", true);

                case "overshootKw":
                    return Applicable(step, step.OvershootKw);

                case "overshootPercent":
                    return Applicable(step, step.OvershootPercent);

                case "t10Seconds":
                    return Applicable(step, step.T10);

                default: // t90Seconds
                    return Applicable(step, step.T90);
            }
        }

        private static (double? Value, string? Unavailable, bool Required) Applicable(
            StepResult step,
            double? value) =>
            !step.Applicable
                ? (null, "step too small to measure (within the tolerance)", false)
                : (value, "the output did not settle, so the value is undefined", true);
    }

    public sealed record RuleCheck(
        int Step,
        string Rule,
        string Metric,
        double? Value,
        string Op,
        double Limit,
        bool Passed,
        string Note);

    public sealed record CriteriaResult(
        string Name,
        bool Passed,
        int StepsEvaluated,
        IReadOnlyList<RuleCheck> Checks,
        IReadOnlyList<string> Problems)
    {
        public IEnumerable<RuleCheck> Failures => Checks.Where(c => !c.Passed);

        public string Describe(RuleCheck check) =>
            check.Value is double value
                ? $"step {check.Step}: {check.Rule} = {value.ToString("0.###", CultureInfo.InvariantCulture)} " +
                  $"(needs {check.Op} {check.Limit.ToString("0.###", CultureInfo.InvariantCulture)})"
                : $"step {check.Step}: {check.Rule}: {check.Note}";
    }

    public sealed class CriteriaException : Exception
    {
        public CriteriaException(string message)
            : base(message)
        {
        }
    }
}
