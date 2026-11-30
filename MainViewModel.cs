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

        // Simulator events. The engine and client exist from the
        // confirmation (GET /status only) until the restore after the
        // run has finished.
        private ScenarioEventEngine? _events;
        private SimulatorClient? _eventsClient;
        private EventCsvWriter? _eventWriter;
        private bool _eventsConfirmed;
        private bool _eventsEndNotified;

        // Restore after the run, in the background.
        private Task? _restoreTask;
        private RestoreReport? _lastRestore;
        private bool _restoreReported;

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
        private string _simulatorStatusText = "";
        private bool _hasSimulatorStatus;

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

            if (TryBuildScenario(
                    out ScenarioDefinition scenario,
                    out string error))
            {
                TimeSpan duration =
                    ScenarioSetpointSource.TotalDuration(scenario.Steps);

                ScenarioHasError = false;

                string events = scenario.HasEvents
                    ? $"{scenario.Events.Count} simulator events (last at " +
                      $"{scenario.LastEventSeconds:0.#} s)"
                    : "";

                ScenarioSummary = scenario.HasSteps
                    ? $"{scenario.Steps.Count} steps, " +
                      $"{ScenarioSetpointSource.FormatDuration(duration)}" +
                      (Settings.ScenarioRepeat ? " per cycle" : " total") +
                      (events.Length > 0 ? ", " + events : "")
                    : $"No setpoint steps, {events}";
            }
            else
            {
                ScenarioHasError = true;
                ScenarioSummary = error;
            }
        }

        // The scenario of the current mode: steps and, for Custom, the
        // simulator events.
        private bool TryBuildScenario(
            out ScenarioDefinition scenario,
            out string error)
        {
            if (Settings.SetpointMode == SetpointMode.Custom)
            {
                return ScenarioParser.TryParse(
                    Settings.CustomSteps,
                    out scenario,
                    out error);
            }

            bool ok = TryBuildScenarioSteps(
                out List<SetpointStep> steps,
                out error);

            scenario = new ScenarioDefinition(
                steps,
                Array.Empty<ScenarioEvent>());

            return ok;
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

                default:
                    steps = new List<SetpointStep>();
                    error = "Not a scenario mode.";
                    return false;
            }
        }

        // Only called after ValidateSettings succeeded. Null when the
        // scenario has no setpoint steps (simulator events only).
        private ISetpointSource? CreateSetpointSource()
        {
            if (Settings.SetpointMode == SetpointMode.Random)
            {
                return new RandomSetpointSource(
                    Settings.SetpointMinMw,
                    Settings.SetpointMaxMw,
                    TimeSpan.FromSeconds(Settings.SendPeriodSeconds));
            }

            TryBuildScenario(out ScenarioDefinition scenario, out _);

            if (!scenario.HasSteps)
                return null;

            return new ScenarioSetpointSource(
                scenario.Steps,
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
            else if (!TryBuildScenario(out ScenarioDefinition scenario, out string scenarioError))
            {
                error = scenarioError;
                return false;
            }
            else if (scenario.HasEvents)
            {
                Settings.SimulatorIp = Settings.SimulatorIp.Trim();

                if (Settings.SimulatorIp.Length == 0)
                {
                    error = "Enter the simulator HTTP IP address.";
                    return false;
                }

                // The events would be sent once, while the setpoints
                // go round again, and the restore only happens at the end.
                if (Settings.ScenarioRepeat)
                {
                    error = "\"Repeat when finished\" can not be used with simulator events.";
                    return false;
                }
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

            if (_restoreTask is { IsCompleted: false })
            {
                error =
                    "The simulator is still being restored after the " +
                    "previous run. Wait a few seconds.";

                return false;
            }

            TryBuildScenario(out ScenarioDefinition scenario, out _);

            // Events are only ever sent after the user saw the plan for
            // exactly these events.
            if (!scenario.HasEvents)
            {
                DiscardPreparedEvents();
            }
            else if (!_eventsConfirmed ||
                     _events == null ||
                     !_events.ScheduledEvents.SequenceEqual(scenario.Events))
            {
                error = "The simulator events have not been confirmed.";
                return false;
            }

            Settings.Save();

            _data = new SimulationData();

            _runStartTime = _data.StartTime;
            _runStopTime = null;

            StartLiveRun();

            _setpointSource = CreateSetpointSource();

            Log.Info(
                (_setpointSource != null
                    ? $"Run started. IEC-104 {Settings.IecIp}:{Settings.IecPort}, " +
                      $"{_setpointSource.Description}. Modbus "
                    : "Run started without setpoints (simulator events only). Modbus ") +
                $"{Settings.ModbusIp}:{Settings.ModbusPort}, " +
                $"HR {Settings.ModbusRegisterAddress}.");

            StartAutoSave();

            // Without setpoint steps nothing is sent over IEC-104.
            if (_setpointSource != null)
            {
                _iecClient = new Iec104Client(
                    Settings.IecIp,
                    Settings.IecPort,
                    (ushort)Settings.IecCommonAddress,
                    (uint)Settings.IecInformationObjectAddress,
                    _data,
                    _setpointSource);
            }

            _modbusReader = new ModbusReader(
                Settings.ModbusIp,
                Settings.ModbusPort,
                (byte)Settings.ModbusUnitId,
                (ushort)Settings.ModbusRegisterAddress,
                _data);

            _modbusReader.Start();

            _iecClient?.Start();

            StartEvents();

            FollowLive = true;

            OnRunningChanged();

            return true;
        }

        public void Stop()
        {
            _stopReason = "Stop pressed";

            StopRun();

            Log.Info("Run stopped.");

            OnRunningChanged();
        }

        // Stops a run that is still going and saves the settings. Waits
        // for the simulator restore, so closing the window never leaves
        // injected faults behind.
        public void Shutdown()
        {
            _stopReason = "window closing";

            StopRun();

            DiscardPreparedEvents();

            if (_restoreTask != null && !_restoreTask.Wait(TimeSpan.FromSeconds(60)))
                Log.Error("The simulator restore did not finish before closing.");

            Settings.Save();
        }

        private string _stopReason = "Stop pressed";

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

            BeginRestore(_stopReason);
        }

        private void StopClients()
        {
            _iecClient?.Stop();

            if (_iecClient != null)
            {
                Log.Info(
                    $"IEC-104 setpoints: {_iecClient.SetpointsConfirmed} confirmed, " +
                    $"{_iecClient.SetpointsRejected} rejected, " +
                    $"{_iecClient.SetpointsUnconfirmed} without confirmation.");
            }

            _iecClient = null;
            _setpointSource = null;

            _modbusReader?.Stop();
            _modbusReader = null;
        }

        // -------------------------------------------------------------
        // Simulator events
        // -------------------------------------------------------------

        // The Custom scenario has "@..." lines.
        public bool ScenarioHasEvents =>
            IsCustomMode &&
            TryBuildScenario(out ScenarioDefinition scenario, out _) &&
            scenario.HasEvents;

        // Reads GET /status (nothing is sent) and works out what the
        // events will do and how they will be undone. The window shows
        // the plan; TryStart only accepts the run after
        // ConfirmSimulatorPlan. Throws InvalidOperationException for
        // invalid settings and SimulatorUnavailableException when
        // /status can not be read.
        public async Task<SimulatorPlan> PrepareSimulatorPlanAsync()
        {
            DiscardPreparedEvents();

            if (!ValidateSettings(out string error))
                throw new InvalidOperationException(error);

            TryBuildScenario(out ScenarioDefinition scenario, out _);

            var client = new SimulatorClient(
                Settings.SimulatorIp,
                Settings.SimulatorPort);

            var engine = new ScenarioEventEngine(client, scenario.Events);

            try
            {
                SimulatorPlan plan = await engine.PrepareAsync();

                _eventsClient = client;
                _events = engine;
                _eventsConfirmed = false;

                return plan;
            }
            catch
            {
                client.Dispose();

                throw;
            }
        }

        // The user has seen the plan of the last PrepareSimulatorPlanAsync
        // and agreed.
        public void ConfirmSimulatorPlan()
        {
            _eventsConfirmed = _events?.Plan is { CanRun: true };
        }

        // A plan that was prepared but not started has sent nothing,
        // so there is nothing to restore.
        private void DiscardPreparedEvents()
        {
            if (_events == null || _events.IsStarted)
                return;

            _events = null;
            _eventsConfirmed = false;

            _eventsClient?.Dispose();
            _eventsClient = null;
        }

        private void StartEvents()
        {
            if (_events == null)
                return;

            // The run's own data and writer, so a restore that finishes
            // after the next Start can not write into the next run.
            SimulationData data = _data;
            EventCsvWriter? writer = _eventWriter;

            _eventsEndNotified = false;
            _lastRestore = null;
            _restoreReported = true;

            _events.Start(
                () => data.Elapsed,
                runEvent =>
                {
                    data.AddEvent(runEvent);
                    writer?.Append(runEvent);
                });

            Log.Info(
                $"Simulator events started: {_events.Total} events to " +
                $"{_eventsClient?.BaseAddress}.");
        }

        // Stops sending events and puts the simulator back, in the
        // background. The window stays usable; Start waits for it.
        private void BeginRestore(string reason)
        {
            ScenarioEventEngine? engine = _events;

            if (engine == null || !engine.IsStarted)
                return;

            SimulatorClient? client = _eventsClient;
            EventCsvWriter? writer = _eventWriter;

            _events = null;
            _eventsClient = null;
            _eventWriter = null;
            _eventsConfirmed = false;

            _restoreReported = false;

            _restoreTask = Task.Run(async () =>
            {
                try
                {
                    _lastRestore = await engine
                        .FinishAsync(reason)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"Simulator restore failed: {ex.Message}");

                    _lastRestore = new RestoreReport(
                        true, false, false,
                        Array.Empty<string>(),
                        new[] { ex.Message });
                }
                finally
                {
                    writer?.Dispose();
                    client?.Dispose();
                }
            });
        }

        // Raised once per run on the UI thread, after the restore.
        public event Action<RestoreReport>? SimulatorRestored;

        // After the run has stopped the restore still adds events, so
        // the run gets them too.
        private void UpdateAfterRestore()
        {
            if (_restoreReported || _restoreTask is not { IsCompleted: true } || _live == null)
                return;

            _restoreReported = true;

            _data.CopyNewSamples(_live.Run);

            if (_lastRestore != null)
                SimulatorRestored?.Invoke(_lastRestore);
        }

        // Once the setpoints are through and all events were sent.
        private void NotifyScenarioEnd()
        {
            if (_events == null || !_events.IsDone || _eventsEndNotified)
                return;

            if (_iecClient != null && !_iecClient.IsFinished)
                return;

            _eventsEndNotified = true;

            Log.Info(
                "The scenario is finished. The simulator stays as the " +
                "scenario left it until you press Stop, which restores it.");
        }

        public string SimulatorStatusText
        {
            get => _simulatorStatusText;
            private set => SetProperty(ref _simulatorStatusText, value);
        }

        public bool HasSimulatorStatus
        {
            get => _hasSimulatorStatus;
            private set => SetProperty(ref _hasSimulatorStatus, value);
        }

        private void UpdateSimulatorStatus()
        {
            string text = "";

            if (_events != null && _events.IsStarted)
            {
                text = $"Simulator: {_events.Sent}/{_events.Total} events sent" +
                       (_events.Failed > 0 ? $", {_events.Failed} FAILED" : "");
            }
            else if (_restoreTask is { IsCompleted: false })
            {
                text = "Simulator: restoring...";
            }
            else if (_lastRestore is { Needed: true } restore)
            {
                text = restore.Ok
                    ? "Simulator: restored"
                    : "Simulator: NOT restored, see the log";
            }

            HasSimulatorStatus = text.Length > 0;
            SimulatorStatusText = text;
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

            NotifyScenarioEnd();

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

                // The simulator events go in a file of their own next to
                // the run, so the columns of the run CSV stay as they are.
                if (_events != null)
                {
                    _eventWriter = new EventCsvWriter(
                        EventCsv.SidecarPath(_autoSavePath));

                    Log.Info($"Simulator events recorded to {_eventWriter.Path}");
                }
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

            UpdateAfterRestore();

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
            UpdateSimulatorStatus();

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
                SetIecStatus(
                    IsRunning
                        ? "IEC-104: not used (no setpoint steps)"
                        : "IEC-104: Stopped",
                    Brushes.Gray);

                return;
            }

            // Whether the peer confirmed the last setpoint (ACT_CON).
            (string confirmation, Brush? warning) = _iecClient.LastConfirmation switch
            {
                SetpointConfirmation.Confirmed => (", last setpoint confirmed", null),
                SetpointConfirmation.Rejected => (", last setpoint REJECTED", Brushes.Firebrick),
                SetpointConfirmation.NoAnswer => (", last setpoint NOT confirmed", Brushes.DarkOrange),
                _ => ("", (Brush?)null)
            };

            if (_iecClient.IsFinished)
            {
                SetIecStatus($"IEC-104: Scenario finished{confirmation}", warning ?? Brushes.SteelBlue);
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
                SetIecStatus($"IEC-104: {next} in {seconds} s{confirmation}", warning ?? Brushes.Green);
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
