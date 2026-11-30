using System.Windows.Media;

namespace HilAutomationSuite
{
    // A row of the Runs tab: the live run or a run loaded from CSV,
    // with its step analysis at the current tolerance.
    public sealed class RunEntry : ObservableObject
    {
        private RunData _run;
        private bool _isVisible = true;
        private RunSummary _summary = StepAnalysis.Summarize(Array.Empty<StepResult>());

        public RunEntry(
            RunData run,
            ScottPlot.Color color,
            bool isLive)
        {
            _run = run;
            Color = color;
            IsLive = isLive;

            var brush = new SolidColorBrush(
                System.Windows.Media.Color.FromArgb(color.A, color.R, color.G, color.B));

            brush.Freeze();

            ColorBrush = brush;
        }

        // Replaced on every Start for the live run.
        public RunData Run
        {
            get => _run;
            set
            {
                _run = value;
                Steps = new List<StepResult>();

                OnPropertyChanged(nameof(StartText));
                OnPropertyChanged(nameof(LengthText));
            }
        }

        public bool IsLive { get; }

        public ScottPlot.Color Color { get; }

        public Brush ColorBrush { get; }

        // Shown on the plot.
        public bool IsVisible
        {
            get => _isVisible;
            set => SetProperty(ref _isVisible, value);
        }

        public List<StepResult> Steps { get; private set; } = new();

        public RunSummary Summary
        {
            get => _summary;
            private set => SetProperty(ref _summary, value);
        }

        public string Name => Run.Name;

        public string StartText => Run.StartTime.ToString("yyyy-MM-dd HH:mm:ss");

        public string LengthText =>
            ScenarioSetpointSource.FormatDuration(TimeSpan.FromSeconds(Run.EndTime));

        // lastStepRunning: see StepAnalysis.Analyze.
        public void Analyze(
            double toleranceKw,
            bool lastStepRunning)
        {
            Steps = StepAnalysis.Analyze(Run, toleranceKw, lastStepRunning);
            Summary = StepAnalysis.Summarize(Steps);

            OnPropertyChanged(nameof(LengthText));
        }

        // File name without extension for exports of the run.
        public string FileStem =>
            IsLive
                ? $"HilAutomationSuite_{Run.StartTime:yyyyMMdd_HHmmss}"
                : Run.Name;

        public override string ToString() => Name;
    }
}
