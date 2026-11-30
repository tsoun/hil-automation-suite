namespace HilAutomationSuite
{
    // Response of the output to one setpoint change. Times are in
    // seconds since the setpoint was sent and null when not reached.
    public record StepResult(
        int Number,
        double Time,
        double Duration,
        double FromKw,
        double ToKw,
        int Samples,
        bool Applicable,
        double? T10,
        double? T90,
        double? Settling,
        double? OvershootKw,
        double? OvershootPercent,
        double? MeanErrorKw,
        double? RmsErrorKw,
        int SteadySamples,
        bool IsComplete,
        // Sample standard deviation (n-1) of the output over the same
        // last quarter. Null with fewer than two samples. Unlike the
        // RMS error it does not include the mean error.
        double? StdDevKw = null)
    {
        public double DeltaKw => ToKw - FromKw;
    }

    // Over the complete steps of a run. Averages and maxima only
    // include the steps where the value was reached.
    public record RunSummary(
        int Steps,
        double? T10Mean,
        double? T90Mean,
        double? T90Max,
        double? SettlingMean,
        double? SettlingMax,
        int NotSettled,
        double? OvershootMaxPercent,
        double? RmsErrorKw);

    public static class StepAnalysis
    {
        // "From" is the mean output over this long before the step.
        public const double PreStepSeconds = 1.0;

        // Mean / RMS error use the last quarter of each step.
        public const double SteadyStateFraction = 0.25;

        public const string Definitions =
            "Each setpoint change is one step.\n" +
            "From: mean output over the 1 s before the step. Δ = To − From.\n" +
            "t10 / t90: time from sending the setpoint until the output has covered 10% / 90% of Δ.\n" +
            "Settling: time after which the output stays within ± tolerance of the setpoint until the next step.\n" +
            "Overshoot: largest excursion past the setpoint, in kW and % of |Δ|. Only for steps that " +
            "settled, so a drop caused by low available power does not count as overshoot.\n" +
            "Mean / RMS error: output − setpoint over the last 25% of the step.\n" +
            "'>' means not reached before the next step. Steps with |Δ| ≤ tolerance get no t10, t90 or overshoot.";

        // lastStepRunning: the run is still live, so the last step's
        // results are provisional.
        public static List<StepResult> Analyze(
            RunData run,
            double toleranceKw,
            bool lastStepRunning)
        {
            List<double> times = run.OutputTime;
            List<double> values = run.OutputValues;

            var (stepTimes, stepValues) = MergeRepeats(run);

            var results = new List<StepResult>(stepTimes.Count);

            for (int i = 0; i < stepTimes.Count; i++)
            {
                bool isLast = i == stepTimes.Count - 1;

                double start = stepTimes[i];

                double end = isLast
                    ? Math.Max(run.EndTime, start)
                    : stepTimes[i + 1];

                int first = RunData.LowerBound(times, start);

                // The last step keeps every remaining sample.
                int last = isLast
                    ? times.Count
                    : RunData.LowerBound(times, end);

                results.Add(AnalyzeStep(
                    i + 1,
                    start,
                    end,
                    stepValues[i],
                    times,
                    values,
                    first,
                    last,
                    toleranceKw,
                    !(isLast && lastStepRunning)));
            }

            return results;
        }

        // A setpoint re-sent with the same value is not a new step.
        private static (List<double> Times, List<double> Values) MergeRepeats(
            RunData run)
        {
            var times = new List<double>();
            var values = new List<double>();

            for (int i = 0; i < run.SetpointTime.Count; i++)
            {
                double value = run.SetpointValues[i];

                if (values.Count > 0 && Math.Abs(value - values[^1]) < 1e-6)
                    continue;

                times.Add(run.SetpointTime[i]);
                values.Add(value);
            }

            return (times, values);
        }

        // Output samples [first, last) belong to the step.
        private static StepResult AnalyzeStep(
            int number,
            double start,
            double end,
            double target,
            List<double> times,
            List<double> values,
            int first,
            int last,
            double toleranceKw,
            bool isComplete)
        {
            int samples = last - first;

            double from = MeanBefore(times, values, first, start - PreStepSeconds);
            double delta = target - from;

            // A change within the band can't be told apart from noise.
            bool applicable =
                samples > 0 &&
                !double.IsNaN(from) &&
                Math.Abs(delta) > toleranceKw;

            double? t10 = null;
            double? t90 = null;
            double peak = 0;

            if (applicable)
            {
                double direction = Math.Sign(delta);

                for (int k = first; k < last; k++)
                {
                    double progress = (values[k] - from) / delta;

                    if (t10 == null && progress >= 0.1)
                        t10 = times[k] - start;

                    if (t90 == null && progress >= 0.9)
                        t90 = times[k] - start;

                    peak = Math.Max(peak, direction * (values[k] - target));
                }
            }

            // Settled from the first sample after the last one outside
            // the band, provided the step ends inside it.
            double? settling = null;

            if (samples > 0 &&
                Math.Abs(values[last - 1] - target) <= toleranceKw)
            {
                int lastOutside = first - 1;

                for (int k = first; k < last; k++)
                {
                    if (Math.Abs(values[k] - target) > toleranceKw)
                        lastOutside = k;
                }

                settling = times[lastOutside + 1] - start;
            }

            // Only for steps that settled: when clouds pull the output
            // below a lowered setpoint, the drop is not an overshoot.
            double? overshoot = applicable && settling != null
                ? peak
                : null;

            double? meanError = null;
            double? rmsError = null;
            double? stdDev = null;
            int steadySamples = 0;

            if (samples > 0)
            {
                double steadyStart = end - SteadyStateFraction * (end - start);

                // At least the last sample, even for a very short step.
                int steadyFirst = Math.Clamp(
                    RunData.LowerBound(times, steadyStart),
                    first,
                    last - 1);

                double sum = 0;
                double sumSquares = 0;

                for (int k = steadyFirst; k < last; k++)
                {
                    double error = values[k] - target;

                    sum += error;
                    sumSquares += error * error;
                }

                steadySamples = last - steadyFirst;

                meanError = sum / steadySamples;
                rmsError = Math.Sqrt(sumSquares / steadySamples);

                if (steadySamples >= 2)
                {
                    // Of the error, which differs from the output by a
                    // constant, so the spread is the same.
                    double variance =
                        (sumSquares - steadySamples * meanError.Value * meanError.Value) /
                        (steadySamples - 1);

                    stdDev = Math.Sqrt(Math.Max(0, variance));
                }
            }

            return new StepResult(
                number,
                start,
                end - start,
                from,
                target,
                samples,
                applicable,
                t10,
                t90,
                settling,
                overshoot,
                overshoot / Math.Abs(delta) * 100,
                meanError,
                rmsError,
                steadySamples,
                isComplete,
                stdDev);
        }

        // Mean output over [windowStart, index), or the last sample
        // before index if none is that recent. NaN if nothing was
        // measured before the step.
        private static double MeanBefore(
            List<double> times,
            List<double> values,
            int index,
            double windowStart)
        {
            if (index == 0)
                return double.NaN;

            double sum = 0;
            int count = 0;

            for (int k = index - 1; k >= 0 && times[k] >= windowStart; k--)
            {
                sum += values[k];
                count++;
            }

            return count > 0
                ? sum / count
                : values[index - 1];
        }

        public static RunSummary Summarize(
            IReadOnlyList<StepResult> steps)
        {
            var complete = steps
                .Where(s => s.IsComplete && s.Samples > 0)
                .ToList();

            // RMS over all steady-state samples, not a mean of RMS
            // values, so long steps weigh more.
            double sumSquares = 0;
            int count = 0;

            foreach (var step in complete)
            {
                if (step.RmsErrorKw is double rms)
                {
                    sumSquares += rms * rms * step.SteadySamples;
                    count += step.SteadySamples;
                }
            }

            return new RunSummary(
                complete.Count,
                Mean(complete.Select(s => s.T10)),
                Mean(complete.Select(s => s.T90)),
                Max(complete.Select(s => s.T90)),
                Mean(complete.Select(s => s.Settling)),
                Max(complete.Select(s => s.Settling)),
                complete.Count(s => s.Settling == null),
                Max(complete.Select(s => s.OvershootPercent)),
                count > 0 ? Math.Sqrt(sumSquares / count) : null);
        }

        private static double? Mean(IEnumerable<double?> values)
        {
            var known = values.OfType<double>().ToList();

            return known.Count > 0 ? known.Average() : null;
        }

        private static double? Max(IEnumerable<double?> values)
        {
            var known = values.OfType<double>().ToList();

            return known.Count > 0 ? known.Max() : null;
        }
    }
}
