using System.Collections.Generic;
using System.Diagnostics;

namespace HilAutomationSuite
{
    // Thread-safe store the clients write into during a run. Both
    // series are timestamped here, from one clock, so setpoints and
    // output samples share a time base no matter when each client
    // connected.
    public class SimulationData
    {
        private readonly object _lock = new();

        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // One entry per setpoint actually sent, so step times are
        // exact instead of rounded to a sample period.
        private readonly List<double> _setpointTime = new();
        private readonly List<double> _setpointValues = new();

        private readonly List<double> _outputTime = new();
        private readonly List<double> _outputValues = new();

        public DateTime StartTime { get; } = DateTime.Now;

        // Seconds since the run started.
        public double Elapsed => _clock.Elapsed.TotalSeconds;

        // The time is taken inside the lock, so samples of the two
        // series are appended in time order. A CSV row for an output
        // sample therefore never misses a setpoint sent before it.
        public void AddSetpoint(double value)
        {
            lock (_lock)
            {
                _setpointTime.Add(Elapsed);
                _setpointValues.Add(value);
            }
        }

        public void AddOutput(double value)
        {
            lock (_lock)
            {
                _outputTime.Add(Elapsed);
                _outputValues.Add(value);
            }
        }

        // Appends the samples added since the previous call. The run's
        // own counts are the read position, so only this method may
        // add to it.
        public void CopyNewSamples(RunData run)
        {
            lock (_lock)
            {
                for (int i = run.SetpointTime.Count; i < _setpointTime.Count; i++)
                {
                    run.SetpointTime.Add(_setpointTime[i]);
                    run.SetpointValues.Add(_setpointValues[i]);
                }

                for (int i = run.OutputTime.Count; i < _outputTime.Count; i++)
                {
                    run.OutputTime.Add(_outputTime[i]);
                    run.OutputValues.Add(_outputValues[i]);
                }
            }
        }
    }
}
