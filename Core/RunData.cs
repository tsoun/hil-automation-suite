namespace HilAutomationSuite
{
    // One run: the live run (copied from SimulationData on the UI
    // timer) or a run loaded from CSV. Only used on the UI thread, so
    // the plot can render straight from these lists.
    public class RunData
    {
        public RunData(
            string name,
            DateTime startTime)
        {
            Name = name;
            StartTime = startTime;
        }

        public string Name { get; }

        public DateTime StartTime { get; }

        // One entry per setpoint sent, in seconds since the start
        // and kW.
        public List<double> SetpointTime { get; } = new();
        public List<double> SetpointValues { get; } = new();

        // Measured output samples, in seconds since the start and kW.
        public List<double> OutputTime { get; } = new();
        public List<double> OutputValues { get; } = new();

        // Simulator actions sent during the run (scenario events and
        // the restore at the end), in the order they were sent.
        public List<RunEvent> Events { get; } = new();

        // Seconds from the start to the end of the recording. For the
        // live run this is "now" until the run is stopped.
        public double EndTime { get; set; }

        // Index of the first sample at or after time, or the count if
        // there is none. The times must be ascending.
        public static int LowerBound(
            List<double> times,
            double time)
        {
            int index = times.BinarySearch(time);

            if (index < 0)
                return ~index;

            // BinarySearch returns any match; step back to the first.
            while (index > 0 && times[index - 1] == time)
                index--;

            return index;
        }
    }
}
