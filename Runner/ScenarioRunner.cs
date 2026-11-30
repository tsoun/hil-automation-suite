using System.Globalization;
using System.IO;

namespace HilAutomationSuite.Runner
{
    // The addresses and limits a run uses, after the settings file and the
    // command line were combined.
    public sealed record RunnerSettings(
        string IecIp,
        int IecPort,
        ushort IecCommonAddress,
        uint IecInformationObjectAddress,
        string ModbusIp,
        int ModbusPort,
        byte ModbusUnit,
        ushort ModbusRegister,
        string SimulatorIp,
        int SimulatorPort,
        TimeSpan SimulatorTimeout,
        double ToleranceKw);

    // One headless run: the same pieces as the GUI's Start (a
    // SimulationData clock, the Modbus reader, the IEC-104 client, the
    // simulator events), a loop instead of the window's timer, and files
    // instead of the plot.
    public sealed class ScenarioRunner
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly RunnerOptions _options;
        private readonly RunnerSettings _settings;
        private readonly ScenarioDefinition _scenario;
        private readonly RunCriteria? _criteria;
        private readonly TextWriter _out;

        public ScenarioRunner(
            RunnerOptions options,
            RunnerSettings settings,
            ScenarioDefinition scenario,
            RunCriteria? criteria,
            TextWriter output)
        {
            _options = options;
            _settings = settings;
            _scenario = scenario;
            _criteria = criteria;
            _out = output;
        }

        public SimulatorClient? SimulatorClient { get; private set; }

        // Checks that the scenario can run and, with events, shows the
        // plan. Returns an exit code to stop with, or null to go on.
        // Sends nothing: the only request is GET /status.
        public async Task<(int? Exit, ScenarioEventEngine? Engine)> PrepareAsync()
        {
            Console.Out.Flush();

            _out.WriteLine(
                $"Scenario {_options.ScenarioPath}: {_scenario.Steps.Count} setpoint steps " +
                $"({ScenarioSetpointSource.FormatDuration(ScenarioSetpointSource.TotalDuration(_scenario.Steps))}), " +
                $"{_scenario.Events.Count} simulator events.");

            if (!_scenario.HasEvents)
                return (_options.DryRun ? ExitCode.Pass : null, null);

            SimulatorClient = new SimulatorClient(
                _settings.SimulatorIp,
                _settings.SimulatorPort,
                _settings.SimulatorTimeout);

            var engine = new ScenarioEventEngine(SimulatorClient, _scenario.Events);

            SimulatorPlan plan;

            try
            {
                plan = await engine.PrepareAsync();
            }
            catch (SimulatorUnavailableException ex)
            {
                _out.WriteLine($"ERROR: {ex.Message}");
                _out.WriteLine("Nothing was sent.");

                return (ExitCode.RunFailed, null);
            }

            _out.WriteLine();
            _out.WriteLine(plan.ToText());

            if (!plan.CanRun)
                return (ExitCode.Usage, null);

            if (_options.DryRun)
            {
                _out.WriteLine("--dry-run: nothing was sent.");

                return (ExitCode.Pass, null);
            }

            if (!_options.Confirm)
            {
                _out.WriteLine(
                    "The scenario has simulator events. Nothing was sent, because " +
                    "--confirm is missing. Check the plan above, then run again with --confirm.");

                return (ExitCode.Usage, null);
            }

            return (null, engine);
        }

        public async Task<int> RunAsync(
            ScenarioEventEngine? engine,
            CancellationToken abort)
        {
            Directory.CreateDirectory(_options.OutputFolder);

            string stem = _options.Name ??
                $"{Path.GetFileNameWithoutExtension(_options.ScenarioPath)}_{DateTime.Now:yyyyMMdd_HHmmss}";

            string csvPath = Path.GetFullPath(Path.Combine(_options.OutputFolder, stem + ".csv"));
            string eventsPath = EventCsv.SidecarPath(csvPath);
            string resultPath = Path.GetFullPath(Path.Combine(_options.OutputFolder, stem + "_result.json"));

            var result = new RunResult
            {
                Scenario = new ScenarioInfo
                {
                    File = Path.GetFullPath(_options.ScenarioPath),
                    SetpointSteps = _scenario.Steps.Count,
                    SimulatorEvents = _scenario.Events.Count,
                    SetpointSeconds = ScenarioSetpointSource.TotalDuration(_scenario.Steps).TotalSeconds,
                    ToleranceKw = _settings.ToleranceKw,
                    TailSeconds = _options.TailSeconds,
                },
                Network = new NetworkInfo
                {
                    Iec = _scenario.HasSteps ? $"{_settings.IecIp}:{_settings.IecPort}" : null,
                    Modbus = $"{_settings.ModbusIp}:{_settings.ModbusPort} unit {_settings.ModbusUnit} HR {_settings.ModbusRegister}",
                    Simulator = engine != null ? $"{_settings.SimulatorIp}:{_settings.SimulatorPort}" : null,
                },
                Files = new FilesInfo
                {
                    Csv = csvPath,
                    Events = engine != null ? eventsPath : null,
                    Result = resultPath,
                },
            };

            var data = new SimulationData();
            var run = new RunData(stem, data.StartTime);

            result.StartedAt = data.StartTime;

            ModbusReader? modbus = null;
            Iec104Client? iec = null;
            EventCsvWriter? eventWriter = null;
            StreamWriter? csv = null;

            RestoreReport? restore = null;

            string endReason = "run ended";

            try
            {
                csv = new StreamWriter(new FileStream(csvPath, FileMode.Create, FileAccess.Write, FileShare.Read));
                csv.WriteLine(RunCsv.Header);

                var rows = new RunCsvWriter();

                if (engine != null)
                    eventWriter = new EventCsvWriter(eventsPath);

                modbus = new ModbusReader(
                    _settings.ModbusIp,
                    _settings.ModbusPort,
                    _settings.ModbusUnit,
                    _settings.ModbusRegister,
                    data);

                if (_scenario.HasSteps)
                {
                    iec = new Iec104Client(
                        _settings.IecIp,
                        _settings.IecPort,
                        _settings.IecCommonAddress,
                        _settings.IecInformationObjectAddress,
                        data,
                        new ScenarioSetpointSource(_scenario.Steps, repeat: false));
                }

                _out.WriteLine($"Run started. Recording to {csvPath}");

                modbus.Start();
                iec?.Start();

                EventCsvWriter? writer = eventWriter;

                engine?.Start(
                    () => data.Elapsed,
                    runEvent =>
                    {
                        data.AddEvent(runEvent);
                        writer?.Append(runEvent);
                    });

                string? error = await WaitForEndAsync(data, run, rows, csv, iec, engine, abort);

                if (error != null)
                {
                    result.Errors.Add(error);
                    endReason = error;
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Unexpected error: {ex.Message}");
                endReason = "unexpected error";

                _out.WriteLine($"ERROR: {ex}");
            }
            finally
            {
                // Stop the data first, so the recording ends where the
                // scenario ended and the restore is not part of it.
                try { iec?.Stop(); } catch { /* shutting down */ }
                try { modbus?.Stop(); } catch { /* shutting down */ }

                data.CopyNewSamples(run);
                run.EndTime = data.Elapsed;
            }

            // The rows of the last samples, then close the file.
            FinishCsv(csv, run);

            // Restore, always, also after an error or Ctrl+C.
            if (engine != null)
            {
                try
                {
                    restore = await engine.FinishAsync(endReason);
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Restore failed: {ex.Message}");
                    restore = new RestoreReport(true, false, false, Array.Empty<string>(), new[] { ex.Message });
                }

                data.CopyNewSamples(run);
            }

            eventWriter?.Dispose();
            SimulatorClient?.Dispose();

            DrainLog();

            return Finish(result, run, data, iec, engine, restore, resultPath);
        }

        // -------------------------------------------------------------
        // The run loop
        // -------------------------------------------------------------

        private RunCsvWriter? _csvRows;

        // Returns null when the scenario ended normally, else why not.
        private async Task<string?> WaitForEndAsync(
            SimulationData data,
            RunData run,
            RunCsvWriter rows,
            StreamWriter csv,
            Iec104Client? iec,
            ScenarioEventEngine? engine,
            CancellationToken abort)
        {
            _csvRows = rows;

            double scenarioSeconds = Math.Max(
                ScenarioSetpointSource.TotalDuration(_scenario.Steps).TotalSeconds,
                _scenario.LastEventSeconds);

            // Every setpoint adds a reconnect to the schedule, so the
            // limit has room for that.
            double limit =
                scenarioSeconds * 1.25 +
                _options.StartupTimeoutSeconds +
                _options.TailSeconds +
                60;

            double? doneAt = null;
            double nextProgress = 5;

            while (true)
            {
                await Task.Delay(250, CancellationToken.None);

                data.CopyNewSamples(run);
                rows.WriteNewRows(run, csv);
                csv.Flush();

                DrainLog();

                double now = data.Elapsed;

                run.EndTime = now;

                if (abort.IsCancellationRequested)
                    return "Interrupted (Ctrl+C or termination signal).";

                if (engine is { HasCrashed: true })
                    return "The simulator event scheduler failed.";

                if (run.OutputTime.Count == 0 && now > _options.StartupTimeoutSeconds)
                {
                    return
                        $"No Modbus sample after {_options.StartupTimeoutSeconds:0} s " +
                        $"({_settings.ModbusIp}:{_settings.ModbusPort}).";
                }

                if (iec != null && run.SetpointTime.Count == 0 && now > _options.StartupTimeoutSeconds)
                {
                    return
                        $"No setpoint sent after {_options.StartupTimeoutSeconds:0} s " +
                        $"(IEC-104 {_settings.IecIp}:{_settings.IecPort}).";
                }

                if (now > limit)
                    return $"The run took longer than the limit of {limit:0} s.";

                if (now >= nextProgress)
                {
                    nextProgress = now + 5;

                    _out.WriteLine(Progress(now, run, iec, engine));
                }

                bool setpointsDone = iec == null || iec.IsFinished;
                bool eventsDone = engine == null || engine.IsDone;

                if (setpointsDone && eventsDone)
                {
                    doneAt ??= now;

                    if (now - doneAt >= _options.TailSeconds)
                    {
                        // The last rows before the caller stops the clients.
                        return null;
                    }
                }
            }
        }

        private static string Progress(
            double now,
            RunData run,
            Iec104Client? iec,
            ScenarioEventEngine? engine)
        {
            string setpoint = run.SetpointValues.Count > 0
                ? $"setpoint {run.SetpointValues[^1]:F1} kW ({run.SetpointValues.Count} sent)"
                : "no setpoint yet";

            string output = run.OutputValues.Count > 0
                ? $"output {run.OutputValues[^1]:F1} kW"
                : "no output yet";

            string events = engine != null
                ? $" | events {engine.Sent}/{engine.Total}" + (engine.Failed > 0 ? $" ({engine.Failed} failed)" : "")
                : "";

            return $"  t={now,6:F1} s | {setpoint} | {output}{events}";
        }

        private void FinishCsv(StreamWriter? csv, RunData run)
        {
            if (csv == null)
                return;

            try
            {
                _csvRows?.WriteNewRows(run, csv);
                csv.Flush();
            }
            finally
            {
                csv.Dispose();
            }
        }

        private void DrainLog()
        {
            while (Log.TryDequeue(out LogEntry entry))
            {
                if (entry.Level == LogLevel.Debug && !_options.Verbose)
                    continue;

                _out.WriteLine(
                    $"  {entry.Time:HH:mm:ss.fff} {entry.Level.ToString().ToUpperInvariant(),-7} {entry.Message}");
            }
        }

        // -------------------------------------------------------------
        // Result
        // -------------------------------------------------------------

        private int Finish(
            RunResult result,
            RunData run,
            SimulationData data,
            Iec104Client? iec,
            ScenarioEventEngine? engine,
            RestoreReport? restore,
            string resultPath)
        {
            result.FinishedAt = DateTime.Now;
            result.DurationS = run.EndTime;
            result.Samples = run.OutputTime.Count;

            for (int i = 0; i < run.SetpointTime.Count; i++)
            {
                result.Setpoints.Add(new SetpointInfo
                {
                    SentS = run.SetpointTime[i],
                    Kw = run.SetpointValues[i],
                });
            }

            // All events, the restore at the end included (source "restore").
            foreach (RunEvent e in run.Events)
            {
                result.Events.Add(new EventInfo
                {
                    Number = e.Number,
                    Source = e.Source,
                    Line = e.Line,
                    Action = e.Action,
                    ScheduledS = e.ScheduledS,
                    SentS = e.SentS,
                    CompletedS = e.CompletedS,
                    LatenessS = e.LatenessS,
                    SentTimestamp = e.SentTime,
                    HttpStatus = e.HttpStatus,
                    Ok = e.Success,
                    Result = e.Result,
                });
            }

            List<StepResult> steps = StepAnalysis.Analyze(run, _settings.ToleranceKw, lastStepRunning: false);

            foreach (StepResult step in steps)
            {
                var info = new StepInfo
                {
                    Number = step.Number,
                    TimeS = step.Time,
                    DurationS = step.Duration,
                    FromKw = double.IsNaN(step.FromKw) ? null : step.FromKw,
                    ToKw = step.ToKw,
                    Samples = step.Samples,
                    Applicable = step.Applicable,
                    T10S = step.T10,
                    T90S = step.T90,
                    SettlingS = step.Settling,
                    OvershootKw = step.OvershootKw,
                    OvershootPct = step.OvershootPercent,
                    MeanErrorKw = step.MeanErrorKw,
                    StdDevKw = step.StdDevKw,
                    RmsErrorKw = step.RmsErrorKw,
                    SteadySamples = step.SteadySamples,
                };

                foreach (RunEvent e in run.Events.Where(e =>
                             e.Source == RunEvent.ScenarioSource &&
                             e.SentS >= step.Time &&
                             e.SentS < step.Time + step.Duration))
                {
                    info.Events.Add(new StepEventInfo
                    {
                        Event = e.Number,
                        Action = e.Action,
                        SentS = e.SentS,
                        OffsetInStepS = e.SentS - step.Time,
                    });
                }

                result.Steps.Add(info);
            }

            // ---- problems that make the run not as scripted -----------

            if (run.OutputTime.Count == 0)
                result.Errors.Add("No Modbus samples were recorded.");

            if (_scenario.HasSteps &&
                result.Errors.Count == 0 &&
                run.SetpointTime.Count != _scenario.Steps.Count)
            {
                result.Errors.Add(
                    $"{run.SetpointTime.Count} of {_scenario.Steps.Count} setpoints were sent.");
            }

            if (iec != null)
            {
                result.Iec = new IecInfo
                {
                    Sent = run.SetpointTime.Count,
                    Confirmed = iec.SetpointsConfirmed,
                    Rejected = iec.SetpointsRejected,
                    Unconfirmed = iec.SetpointsUnconfirmed,
                };

                // A refusal is certain: the step did not happen.
                if (iec.SetpointsRejected > 0)
                {
                    result.Errors.Add(
                        $"{iec.SetpointsRejected} setpoint(s) were rejected by the IEC-104 peer.");
                }

                // No answer may only mean the peer does not confirm.
                if (iec.SetpointsUnconfirmed > 0)
                {
                    result.Warnings.Add(
                        $"{iec.SetpointsUnconfirmed} of {run.SetpointTime.Count} setpoint(s) " +
                        "got no confirmation (ACT_CON) from the IEC-104 peer.");
                }
            }

            if (engine != null)
            {
                if (engine.Sent != engine.Total && result.Errors.Count == 0)
                    result.Errors.Add($"{engine.Sent} of {engine.Total} simulator events were sent.");

                if (engine.Failed > 0)
                    result.Errors.Add($"{engine.Failed} simulator event(s) were not accepted (see events).");

                result.Simulator = new SimulatorInfo
                {
                    Url = engine.Plan?.Simulator.ToString() ?? "",
                    BaselineFrequencyHz = engine.Plan?.Baseline.FrequencyHz,
                    BaselineVoltageKv = engine.Plan?.Baseline.VoltageKv,
                    BaselineIrradiance = engine.Plan?.Baseline.Irradiance,
                    BaselineAuxKw = engine.Plan?.Baseline.AuxKw,
                    BaselineFaultsActive = engine.Plan?.Baseline.FaultsActive,
                    Warnings = engine.Plan?.Warnings.ToList() ?? new List<string>(),
                    RestoreNeeded = restore?.Needed ?? false,
                    RestoreOk = restore?.Ok ?? true,
                    RestoreVerified = restore?.Verified ?? true,
                    RestoreActions = restore?.Actions.ToList() ?? new List<string>(),
                    RestoreProblems = restore?.Problems.ToList() ?? new List<string>(),
                    EventsSent = engine.Sent,
                    EventsFailed = engine.Failed,
                };
            }

            // ---- criteria ---------------------------------------------

            CriteriaResult? criteria = null;

            if (_criteria != null)
            {
                criteria = _criteria.Evaluate(steps);

                result.Criteria = new CriteriaInfo
                {
                    Name = criteria.Name,
                    File = _options.CriteriaPath ?? "",
                    Passed = criteria.Passed,
                    StepsEvaluated = criteria.StepsEvaluated,
                    Problems = criteria.Problems.ToList(),
                    Checks = criteria.Checks.ToList(),
                    Failed = criteria.Checks.Count(c => !c.Passed),
                };
            }

            // ---- verdict ----------------------------------------------

            bool restoreFailed = restore is { Ok: false };

            if (restoreFailed)
            {
                result.ExitCode = ExitCode.RestoreFailed;
                result.Verdict = "ERROR";
            }
            else if (result.Errors.Count > 0)
            {
                result.ExitCode = ExitCode.RunFailed;
                result.Verdict = "ERROR";
            }
            else if (criteria is { Passed: false })
            {
                result.ExitCode = ExitCode.CriteriaFailed;
                result.Verdict = "FAIL";
            }
            else
            {
                result.ExitCode = ExitCode.Pass;
                result.Verdict = "PASS";
            }

            result.Write(resultPath);

            PrintSummary(result, criteria, steps);

            return result.ExitCode;
        }

        private void PrintSummary(
            RunResult result,
            CriteriaResult? criteria,
            IReadOnlyList<StepResult> steps)
        {
            _out.WriteLine();
            _out.WriteLine(
                $"Run finished after {result.DurationS:F1} s, {result.Samples} samples, " +
                $"{result.Setpoints.Count} setpoints, {steps.Count} steps.");

            if (result.Iec is IecInfo iecInfo)
            {
                _out.WriteLine(
                    $"IEC-104: {iecInfo.Sent} setpoints sent, {iecInfo.Confirmed} confirmed, " +
                    $"{iecInfo.Rejected} rejected, {iecInfo.Unconfirmed} without confirmation.");
            }

            foreach (string error in result.Errors)
                _out.WriteLine($"ERROR: {error}");

            foreach (string warning in result.Warnings)
                _out.WriteLine($"WARNING: {warning}");

            if (result.Simulator is { RestoreNeeded: true } sim)
            {
                _out.WriteLine(
                    sim.RestoreOk
                        ? "Simulator restored and checked with GET /status."
                        : "Simulator NOT restored: " + string.Join("; ", sim.RestoreProblems));
            }

            if (criteria != null)
            {
                _out.WriteLine(
                    $"Criteria \"{criteria.Name}\": {(criteria.Passed ? "passed" : "FAILED")} " +
                    $"({criteria.StepsEvaluated} steps, {criteria.Checks.Count(c => !c.Passed)} failed checks)");

                foreach (string problem in criteria.Problems)
                    _out.WriteLine($"  {problem}");

                foreach (RuleCheck failure in criteria.Failures)
                    _out.WriteLine($"  FAIL {criteria.Describe(failure)}");
            }
            else
            {
                _out.WriteLine("No criteria file: the verdict only says whether the run went as scripted.");
            }

            _out.WriteLine($"Result: {result.Verdict} (exit code {result.ExitCode})");
            _out.WriteLine($"  {result.Files.Csv}");

            if (result.Files.Events != null)
                _out.WriteLine($"  {result.Files.Events}");

            _out.WriteLine($"  {result.Files.Result}");
        }
    }
}
