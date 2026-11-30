using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Media;

namespace HilAutomationSuite
{
    // Everything the window shows except the plot: the settings, the
    // clients of the current run and its recording, the runs and
    // their analysis, the log and the status bar. The window calls
    // Tick() on its timer and handles the dialogs and the plot.
    public sealed class MainViewModel : ObservableObject
    {
        private const int MaxLogEntries = 5000;

        private const string LiveRunName = "Current run";

        public static readonly ScottPlot.Color SetpointColor =
            ScottPlot.Color.FromHex("#1F77B4");

        public static readonly ScottPlot.Color OutputColor =
            ScottPlot.Color.FromHex("#FF7F0E");

        // Loaded runs, in the order they are handed out. Distinct
        // from the live run's two colors.
        private static readonly ScottPlot.Color[] RunColors =
        {
            ScottPlot.Color.FromHex("#2CA02C"),
            ScottPlot.Color.FromHex("#D62728"),
            ScottPlot.Color.FromHex("#9467BD"),
            ScottPlot.Color.FromHex("#8C564B"),
            ScottPlot.Color.FromHex("#E377C2"),
            ScottPlot.Color.FromHex("#7F7F7F"),
            ScottPlot.Color.FromHex("#BCBD22"),
            ScottPlot.Color.FromHex("#17BECF")
        };

        // A fresh SimulationData is created on every Start, so
        // threads of a previous run can never write into the plot.
        private SimulationData _data = new();

        // Wall-clock start of the current run, for file names.
        private DateTime _runStartTime = DateTime.Now;

        // Null while running.
        private DateTime? _runStopTime;

        private DateTime _nextLiveAnalysis;

        // Automatic CSV recording of the live run.
        private StreamWriter? _autoSaveWriter;
        private RunCsvWriter? _autoSaveRows;
        private string _autoSavePath = "";

        private Iec104Client? _iecClient;
        private ISetpointSource? _setpointSource;
        private ModbusReader? _modbusReader;

        private RunEntry? _live;
        private RunEntry? _analyzedRun;
        private ObservableCollection<StepRow> _stepRows = new();

        private bool _followLive = true;
        private bool _showProtocolDetails;

        private string _scenarioSummary = "";
        private bool _scenarioHasError;

        private string _iecStatusText = "";
        private Brush _iecStatusBrush = Brushes.Gray;
        private string _modbusStatusText = "";
        private Brush _modbusStatusBrush = Brushes.Gray;
        private string _runTimeText = "";
        private string _samplesText = "";
        private string _valuesText = "";

        public MainViewModel()
        {
            Settings = AppSettings.Load();

            Settings.PropertyChanged += Settings_PropertyChanged;

            UpdateScenarioSummary();
            UpdateStatus();

            Log.Info("Ready. Check the settings and press Start.");
        }

        public AppSettings Settings { get; }

        public bool IsRunning => _live != null && _runStopTime == null;

        // Settings can only be changed while stopped.
        public bool IsStopped => !IsRunning;

        public DateTime RunStartTime => _runStartTime;

        public bool FollowLive
        {
            get => _followLive;
            set => SetProperty(ref _followLive, value);
        }

        // -------------------------------------------------------------
        // Setpoint mode / scenario
        // -------------------------------------------------------------

        // Order matches the items of the "Mode" combo box.
        public int SetpointModeIndex
        {
            get => (int)Settings.SetpointMode;
            set => Settings.SetpointMode = (SetpointMode)value;
        }

        public bool IsRandomMode => Settings.SetpointMode == SetpointMode.Random;

        public bool IsStaircaseMode => Settings.SetpointMode == SetpointMode.Staircase;

        public bool IsCustomMode => Settings.SetpointMode == SetpointMode.Custom;

        public bool IsScenarioMode => !IsRandomMode;

        // Step count and duration of the scenario, or why it is invalid.
        public string ScenarioSummary
        {
            get => _scenarioSummary;
            private set => SetProperty(ref _scenarioSummary, value);
        }

        public bool ScenarioHasError
        {
            get => _scenarioHasError;
            private set => SetProperty(ref _scenarioHasError, value);
        }

        private void Settings_PropertyChanged(
            object? sender,
            PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AppSettings.SetpointMode):
                    OnPropertyChanged(nameof(SetpointModeIndex));
                    OnPropertyChanged(nameof(IsRandomMode));
                    OnPropertyChanged(nameof(IsStaircaseMode));
                    OnPropertyChanged(nameof(IsCustomMode));
                    OnPropertyChanged(nameof(IsScenarioMode));
                    break;

                case nameof(AppSettings.ToleranceKw):
                    ReanalyzeAll();
                    return;
            }

            UpdateScenarioSummary();
        }

        private void UpdateScenarioSummary()
        {
            if (IsRandomMode)
                return;

            if (TryBuildScenarioSteps(
                    out List<SetpointStep> steps,
                    out string error))
            {
                TimeSpan duration =
                    ScenarioSetpointSource.TotalDuration(steps);

                ScenarioHasError = false;

                ScenarioSummary =
                    $"{steps.Count} steps, " +
                    $"{ScenarioSetpointSource.FormatDuration(duration)}" +
                    (Settings.ScenarioRepeat ? " per cycle" : " total");
            }
            else
            {
                ScenarioHasError = true;
                ScenarioSummary = error;
            }
        }

        private bool TryBuildScenarioSteps(
            out List<SetpointStep> steps,
            out string error)
        {
            switch (Settings.SetpointMode)
            {
                case SetpointMode.Staircase:
                    double start = Settings.StairStartMw;
                    double end = Settings.StairEndMw;
                    double step = Settings.StairStepMw;

                    if (step <= 0)
                    {
                        steps = new List<SetpointStep>();
                        error = "Step must be above 0.";
                        return false;
                    }

                    // Checked before building so a tiny step can't
                    // allocate millions of steps.
                    if (Math.Abs(end - start) / step >
                        ScenarioSetpointSource.MaxSteps / 2)
                    {
                        steps = new List<SetpointStep>();
                        error = "Too many steps, use a larger Step.";
                        return false;
                    }

                    steps = ScenarioSetpointSource.Staircase(
                        start,
                        end,
                        step,
                        TimeSpan.FromSeconds(Settings.StairHoldSeconds),
                        Settings.StairReturnToStart);

                    error = "";
                    return true;

                case SetpointMode.Custom:
                    return ScenarioSetpointSource.TryParse(
                        Settings.CustomSteps,
                        out steps,
                        out error);

                default:
                    steps = new List<SetpointStep>();
                    error = "Not a scenario mode.";
                    return false;
            }
        }

        // Only called after ValidateSettings succeeded.
        private ISetpointSource CreateSetpointSource()
        {
            if (Settings.SetpointMode == SetpointMode.Random)
            {
                return new RandomSetpointSource(
                    Settings.SetpointMinMw,
                    Settings.SetpointMaxMw,
                    TimeSpan.FromSeconds(Settings.SendPeriodSeconds));
            }

            TryBuildScenarioSteps(out List<SetpointStep> steps, out _);

            return new ScenarioSetpointSource(
                steps,
                Settings.ScenarioRepeat);
        }

        private bool ValidateSettings(
            out string error)
        {
            Settings.IecIp = Settings.IecIp.Trim();
            Settings.ModbusIp = Settings.ModbusIp.Trim();
            Settings.AutoSaveFolder = Settings.AutoSaveFolder.Trim();

            if (Settings.IecIp.Length == 0)
            {
                error = "Enter the IEC-104 IP address.";
                return false;
            }

            if (Settings.ModbusIp.Length == 0)
            {
                error = "Enter the Modbus IP address.";
                return false;
            }

            if (Settings.AutoSaveEnabled &&
                Settings.AutoSaveFolder.Length == 0)
            {
                error = "Choose a folder for the automatic CSV recording.";
                return false;
            }

            if (Settings.SetpointMode == SetpointMode.Random)
            {
                if (Settings.SetpointMinMw >= Settings.SetpointMaxMw)
                {
                    error = "Setpoint Min must be lower than Max.";
                    return false;
                }
            }
            else if (!TryBuildScenarioSteps(out _, out string scenarioError))
            {
                error = scenarioError;
                return false;
            }

            error = "";
            return true;
        }

        // -------------------------------------------------------------
        // Start / Stop
        // -------------------------------------------------------------

        // False, with the reason, when the settings are invalid.
        public bool TryStart(
            out string error)
        {
            if (!ValidateSettings(out error))
                return false;

            Settings.Save();

            _data = new SimulationData();

            _runStartTime = _data.StartTime;
            _runStopTime = null;

            StartLiveRun();

            _setpointSource = CreateSetpointSource();

            Log.Info(
                $"Run started. IEC-104 {Settings.IecIp}:{Settings.IecPort}, " +
                $"{_setpointSource.Description}. Modbus " +
                $"{Settings.ModbusIp}:{Settings.ModbusPort}, " +
                $"HR {Settings.ModbusRegisterAddress}.");

            StartAutoSave();

            _iecClient = new Iec104Client(
                Settings.IecIp,
                Settings.IecPort,
                (ushort)Settings.IecCommonAddress,
                (uint)Settings.IecInformationObjectAddress,
                _data,
                _setpointSource);

            _modbusReader = new ModbusReader(
                Settings.ModbusIp,
                Settings.ModbusPort,
                (byte)Settings.ModbusUnitId,
                (ushort)Settings.ModbusRegisterAddress,
                _data);

            _modbusReader.Start();

            _iecClient.Start();

            FollowLive = true;

            OnRunningChanged();

            return true;
        }

        public void Stop()
        {
            StopRun();

            Log.Info("Run stopped.");

            OnRunningChanged();
        }

        // Stops a run that is still going and saves the settings.
        public void Shutdown()
        {
            StopRun();

            Settings.Save();
        }

        private void OnRunningChanged()
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsStopped));

            UpdateStatus();
        }

        // Stops the clients and finishes the live run: its last
        // samples are copied, recorded and analyzed.
        private void StopRun()
        {
            StopClients();

            if (_live == null || _runStopTime != null)
                return;

            _runStopTime = DateTime.Now;

            _data.CopyNewSamples(_live.Run);
            _live.Run.EndTime = _data.Elapsed;

            StopAutoSave();

            Analyze(_live);
        }

        private void StopClients()
        {
            _iecClient?.Stop();
            _iecClient = null;
            _setpointSource = null;

            _modbusReader?.Stop();
            _modbusReader = null;
        }

        // -------------------------------------------------------------
        // Runs
        // -------------------------------------------------------------

        // The rows of the Runs tab. The live run is always first and
        // only exists after the first Start.
        public ObservableCollection<RunEntry> Runs { get; } = new();

        public RunEntry? Live => _live;

        // Run whose steps the Step response tab shows.
        public RunEntry? AnalyzedRun
        {
            get => _analyzedRun;
            set
            {
                if (SetProperty(ref _analyzedRun, value))
                    UpdateStepRows(reset: true);
            }
        }

        public ObservableCollection<StepRow> StepRows
        {
            get => _stepRows;
            private set => SetProperty(ref _stepRows, value);
        }

        // Raised when the live run gets a new step, so the table can
        // scroll to it.
        public event Action? StepRowsAppended;

        private void StartLiveRun()
        {
            var run = new RunData(LiveRunName, _data.StartTime);

            if (_live == null)
            {
                _live = new RunEntry(run, OutputColor, isLive: true);

                Runs.Insert(0, _live);
            }
            else
            {
                _live.Run = run;
            }

            _live.IsVisible = true;

            _nextLiveAnalysis = DateTime.Now;

            Analyze(_live);

            if (AnalyzedRun == _live)
                UpdateStepRows(reset: true);
            else
                AnalyzedRun = _live;
        }

        // Copies the new samples of the live run, records them and
        // re-analyzes the run about once per second.
        private void UpdateLiveRun()
        {
            if (_live == null || !IsRunning)
                return;

            _data.CopyNewSamples(_live.Run);
            _live.Run.EndTime = _data.Elapsed;

            WriteAutoSave();

            if (DateTime.Now >= _nextLiveAnalysis)
            {
                _nextLiveAnalysis = DateTime.Now.AddSeconds(1);

                Analyze(_live);
            }
        }

        private void Analyze(RunEntry entry)
        {
            entry.Analyze(
                Settings.ToleranceKw,
                entry.IsLive && IsRunning);

            if (entry == AnalyzedRun)
                UpdateStepRows(reset: false);
        }

        // After a tolerance change every row changes, so the table is
        // rebuilt instead of updated row by row.
        private void ReanalyzeAll()
        {
            foreach (RunEntry entry in Runs)
            {
                entry.Analyze(
                    Settings.ToleranceKw,
                    entry.IsLive && IsRunning);
            }

            UpdateStepRows(reset: true);
        }

        // Rows are updated in place, so a selected step stays selected
        // while the live run grows.
        private void UpdateStepRows(bool reset)
        {
            List<StepResult> steps = AnalyzedRun?.Steps ?? new List<StepResult>();

            if (reset)
            {
                StepRows = new ObservableCollection<StepRow>(
                    steps.Select(step => new StepRow(step)));

                return;
            }

            int common = Math.Min(StepRows.Count, steps.Count);

            for (int i = 0; i < common; i++)
            {
                var row = new StepRow(steps[i]);

                if (!row.Equals(StepRows[i]))
                    StepRows[i] = row;
            }

            while (StepRows.Count > steps.Count)
                StepRows.RemoveAt(StepRows.Count - 1);

            bool appended = steps.Count > StepRows.Count;

            for (int i = StepRows.Count; i < steps.Count; i++)
                StepRows.Add(new StepRow(steps[i]));

            if (appended && AnalyzedRun?.IsLive == true)
                StepRowsAppended?.Invoke();
        }

        public RunEntry AddLoadedRun(RunData run)
        {
            // The first color no other loaded run is using.
            ScottPlot.Color color = RunColors
                .Cast<ScottPlot.Color?>()
                .FirstOrDefault(c => !Runs.Any(r => r.Color.Equals(c)))
                ?? RunColors[Runs.Count % RunColors.Length];

            var entry = new RunEntry(run, color, isLive: false);

            Runs.Add(entry);

            Analyze(entry);

            return entry;
        }

        // The live run can't be removed.
        public void RemoveRuns(IEnumerable<RunEntry> entries)
        {
            foreach (RunEntry entry in entries.Where(e => !e.IsLive).ToList())
                Runs.Remove(entry);

            if (AnalyzedRun == null || !Runs.Contains(AnalyzedRun))
                AnalyzedRun = Runs.FirstOrDefault();
        }

        public bool HasLiveData =>
            _live != null && _live.Run.OutputTime.Count > 0;

        // -------------------------------------------------------------
        // Recording
        // -------------------------------------------------------------

        private void StartAutoSave()
        {
            if (!Settings.AutoSaveEnabled || _live == null)
                return;

            _autoSavePath = Path.Combine(
                Settings.AutoSaveFolder,
                $"{_live.FileStem}.csv");

            try
            {
                Directory.CreateDirectory(Settings.AutoSaveFolder);

                // FileShare.Read, so the file can be looked at while
                // the run goes on.
                _autoSaveWriter = new StreamWriter(
                    new FileStream(
                        _autoSavePath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.Read));

                _autoSaveWriter.WriteLine(RunCsv.Header);

                _autoSaveRows = new RunCsvWriter();

                Log.Info($"Recording to {_autoSavePath}");
            }
            catch (Exception ex)
            {
                Log.Error(
                    $"Could not start recording to {_autoSavePath}: {ex.Message}");

                CloseAutoSave();
            }
        }

        // Appends the rows of the samples copied since the last call.
        private void WriteAutoSave()
        {
            if (_autoSaveWriter == null ||
                _autoSaveRows == null ||
                _live == null)
            {
                return;
            }

            try
            {
                _autoSaveRows.WriteNewRows(_live.Run, _autoSaveWriter);

                // Flushed every tick, so a crash loses at most the
                // last 250 ms.
                _autoSaveWriter.Flush();
            }
            catch (Exception ex)
            {
                Log.Error($"Recording stopped: {ex.Message}");

                CloseAutoSave();
            }
        }

        private void StopAutoSave()
        {
            if (_autoSaveWriter == null)
                return;

            WriteAutoSave();

            if (_autoSaveWriter != null)
                Log.Info($"Run recorded to {_autoSavePath}");

            CloseAutoSave();
        }

        private void CloseAutoSave()
        {
            try
            {
                _autoSaveWriter?.Dispose();
            }
            catch
            {
                // Already reported by the write that failed.
            }

            _autoSaveWriter = null;
            _autoSaveRows = null;
        }

        // -------------------------------------------------------------
        // Event log
        // -------------------------------------------------------------

        // Every entry is kept, so "Show protocol details" can be
        // toggled after the fact.
        public ObservableCollection<LogEntry> LogEntries { get; } = new();

        public bool ShowProtocolDetails
        {
            get => _showProtocolDetails;
            set => SetProperty(ref _showProtocolDetails, value);
        }

        public void ClearLog()
        {
            LogEntries.Clear();
        }

        private void DrainLog()
        {
            while (Log.TryDequeue(out LogEntry entry))
                LogEntries.Add(entry);

            while (LogEntries.Count > MaxLogEntries)
                LogEntries.RemoveAt(0);
        }

        // -------------------------------------------------------------
        // Periodic refresh and status bar
        // -------------------------------------------------------------

        public void Tick()
        {
            UpdateLiveRun();

            DrainLog();

            UpdateStatus();
        }

        public string IecStatusText
        {
            get => _iecStatusText;
            private set => SetProperty(ref _iecStatusText, value);
        }

        public Brush IecStatusBrush
        {
            get => _iecStatusBrush;
            private set => SetProperty(ref _iecStatusBrush, value);
        }

        public string ModbusStatusText
        {
            get => _modbusStatusText;
            private set => SetProperty(ref _modbusStatusText, value);
        }

        public Brush ModbusStatusBrush
        {
            get => _modbusStatusBrush;
            private set => SetProperty(ref _modbusStatusBrush, value);
        }

        public string RunTimeText
        {
            get => _runTimeText;
            private set => SetProperty(ref _runTimeText, value);
        }

        public string SamplesText
        {
            get => _samplesText;
            private set => SetProperty(ref _samplesText, value);
        }

        public string ValuesText
        {
            get => _valuesText;
            private set => SetProperty(ref _valuesText, value);
        }

        private void UpdateStatus()
        {
            UpdateIecStatus();
            UpdateModbusStatus();

            if (_live == null)
            {
                RunTimeText = "Run --:--:--";
                SamplesText = "0 samples";
                ValuesText = "";
                return;
            }

            TimeSpan runTime =
                (_runStopTime ?? DateTime.Now) - _runStartTime;

            RunTimeText = $"Run {runTime:hh\\:mm\\:ss}";

            RunData run = _live.Run;

            SamplesText =
                $"{run.OutputTime.Count:N0} samples" +
                (_autoSaveWriter != null ? ", recording to CSV" : "");

            if (run.SetpointValues.Count > 0 &&
                run.OutputValues.Count > 0)
            {
                double setpoint = run.SetpointValues[^1];
                double output = run.OutputValues[^1];

                ValuesText =
                    $"Setpoint {setpoint:F1} kW    " +
                    $"Output {output:F1} kW    " +
                    $"Δ {output - setpoint:+0.0;-0.0;0.0} kW";
            }
            else if (run.OutputValues.Count > 0)
            {
                ValuesText = $"Output {run.OutputValues[^1]:F1} kW";
            }
            else
            {
                ValuesText = "";
            }
        }

        // The IEC-104 simulator drops every connection ~0.5 s after
        // STARTDT, so the client connects once per setpoint and
        // "Connected" is only a short blip.
        private void UpdateIecStatus()
        {
            if (_iecClient == null)
            {
                SetIecStatus("IEC-104: Stopped", Brushes.Gray);
                return;
            }

            if (_iecClient.IsFinished)
            {
                SetIecStatus("IEC-104: Scenario finished", Brushes.SteelBlue);
                return;
            }

            if (_iecClient.IsConnected)
            {
                SetIecStatus("IEC-104: Sending", Brushes.Green);
                return;
            }

            int seconds = SecondsUntil(_iecClient.NextSendTime);

            string progress = _setpointSource?.Progress ?? "";

            string next = progress.Length > 0
                ? $"{progress}, next"
                : "Next setpoint";

            if (_iecClient.LastConnectFailed)
                SetIecStatus($"IEC-104: Connect failed, retry in {seconds} s", Brushes.Firebrick);
            else
                SetIecStatus($"IEC-104: {next} in {seconds} s", Brushes.Green);
        }

        private void UpdateModbusStatus()
        {
            if (_modbusReader == null)
            {
                SetModbusStatus("Modbus: Stopped", Brushes.Gray);
            }
            else if (_modbusReader.IsConnected)
            {
                SetModbusStatus("Modbus: Connected", Brushes.Green);
            }
            else if (_modbusReader.HasFailed)
            {
                int seconds = SecondsUntil(_modbusReader.NextRetryTime);

                SetModbusStatus(
                    seconds > 0
                        ? $"Modbus: Not connected, retry in {seconds} s"
                        : "Modbus: Reconnecting...",
                    Brushes.Firebrick);
            }
            else
            {
                SetModbusStatus("Modbus: Connecting...", Brushes.DarkOrange);
            }
        }

        private void SetIecStatus(string text, Brush brush)
        {
            IecStatusText = text;
            IecStatusBrush = brush;
        }

        private void SetModbusStatus(string text, Brush brush)
        {
            ModbusStatusText = text;
            ModbusStatusBrush = brush;
        }

        private static int SecondsUntil(DateTime time) =>
            Math.Max(
                0,
                (int)Math.Ceiling((time - DateTime.Now).TotalSeconds));
    }
}
