namespace HilAutomationSuite
{
    // Order matches the items of the "Mode" combo box.
    public enum SetpointMode
    {
        Random,
        Staircase,
        Custom
    }

    public readonly record struct SetpointStep(
        double ValueMw,
        TimeSpan Hold);

    // Decides which setpoint the IEC-104 client sends next and for
    // how long it is held. Next() is only called by the setpoint
    // thread; Progress is read by the UI.
    public interface ISetpointSource
    {
        // Null once the scenario has finished.
        SetpointStep? Next();

        // Short status for the status bar, e.g. "Step 3/6".
        // Empty when there is nothing to report.
        string Progress { get; }

        // One-line description for the log.
        string Description { get; }
    }

    public class RandomSetpointSource : ISetpointSource
    {
        private readonly Random _random = new();

        private readonly double _minMw;
        private readonly double _maxMw;
        private readonly TimeSpan _period;

        public RandomSetpointSource(
            double minMw,
            double maxMw,
            TimeSpan period)
        {
            _minMw = minMw;
            _maxMw = maxMw;
            _period = period;
        }

        public SetpointStep? Next() =>
            new SetpointStep(
                _minMw + _random.NextDouble() * (_maxMw - _minMw),
                _period);

        public string Progress => "";

        public string Description =>
            $"random setpoints {_minMw:0.###}–{_maxMw:0.###} MW " +
            $"every {_period.TotalSeconds:0} s";
    }

    public class ScenarioSetpointSource : ISetpointSource
    {
        public const int MaxSteps = 10000;

        private readonly IReadOnlyList<SetpointStep> _steps;
        private readonly bool _repeat;

        // Index of the step handed out last; -1 before the first,
        // _steps.Count once finished. Written by the setpoint
        // thread only.
        private volatile int _index = -1;
        private volatile int _cycle = 1;

        public ScenarioSetpointSource(
            IReadOnlyList<SetpointStep> steps,
            bool repeat)
        {
            if (steps.Count == 0)
                throw new ArgumentException("A scenario needs at least one step.", nameof(steps));

            _steps = steps;
            _repeat = repeat;
        }

        public SetpointStep? Next()
        {
            int next = _index + 1;

            if (next >= _steps.Count)
            {
                if (!_repeat)
                {
                    _index = _steps.Count;
                    return null;
                }

                next = 0;
                _cycle++;
            }

            _index = next;

            return _steps[next];
        }

        public string Progress
        {
            get
            {
                int index = _index;

                if (index < 0)
                    return "";

                if (index >= _steps.Count)
                    return "Finished";

                return _repeat
                    ? $"Step {index + 1}/{_steps.Count}, cycle {_cycle}"
                    : $"Step {index + 1}/{_steps.Count}";
            }
        }

        public string Description =>
            $"scenario of {_steps.Count} steps " +
            $"({FormatDuration(TotalDuration(_steps))}" +
            $"{(_repeat ? " per cycle, repeating" : "")})";

        // -------------------------------------------------------------
        // Scenario builders
        // -------------------------------------------------------------

        // Start, Start ± Step, ... up to End. If Step does not divide
        // the range, the last step is shorter so End is always
        // reached. With returnToStart the staircase is walked back
        // down to Start afterwards (the peak is not repeated).
        public static List<SetpointStep> Staircase(
            double startMw,
            double endMw,
            double stepMw,
            TimeSpan hold,
            bool returnToStart)
        {
            var values = new List<double>();

            double direction = Math.Sign(endMw - startMw);

            int fullSteps = (int)Math.Floor(
                Math.Abs(endMw - startMw) / stepMw + 1e-9);

            for (int i = 0; i <= fullSteps; i++)
            {
                // Rounded so 0.1-type steps don't send 1.5000000002.
                values.Add(Math.Round(startMw + direction * i * stepMw, 6));
            }

            if (Math.Abs(values[^1] - endMw) > 1e-9)
                values.Add(endMw);

            if (returnToStart)
            {
                for (int i = values.Count - 2; i >= 0; i--)
                    values.Add(values[i]);
            }

            return values
                .Select(v => new SetpointStep(v, hold))
                .ToList();
        }

        public static TimeSpan TotalDuration(
            IEnumerable<SetpointStep> steps) =>
            TimeSpan.FromTicks(steps.Sum(s => s.Hold.Ticks));

        public static string FormatDuration(TimeSpan duration)
        {
            if (duration.TotalHours >= 1)
                return $"{(int)duration.TotalHours} h {duration.Minutes} min";

            if (duration.TotalMinutes >= 1)
                return $"{duration.Minutes} min {duration.Seconds} s";

            return $"{duration.Seconds} s";
        }
    }
}
