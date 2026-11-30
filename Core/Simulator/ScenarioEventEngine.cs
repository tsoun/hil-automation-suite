using System.Globalization;

namespace HilAutomationSuite
{
    public sealed record RestoreReport(
        // False when the scenario never reached the simulator, so there
        // was nothing to put back.
        bool Needed,
        // Every restore request was answered with success.
        bool RequestsSucceeded,
        // GET /status afterwards shows the baseline values (and no faults).
        bool Verified,
        IReadOnlyList<string> Actions,
        IReadOnlyList<string> Problems)
    {
        public bool Ok => !Needed || (RequestsSucceeded && Verified);

        public static RestoreReport NotNeeded { get; } =
            new(false, true, true, Array.Empty<string>(), Array.Empty<string>());
    }

    // Sends the actions of a scenario to the simulator at their times on
    // the run clock, records when each one really went out, and puts the
    // simulator back when the run ends.
    //
    //   var engine = new ScenarioEventEngine(client, events);
    //   SimulatorPlan plan = await engine.PrepareAsync();   // GET /status only
    //   ... the user confirms the plan ...
    //   engine.Start(() => data.Elapsed, data.AddEvent);    // first POST at its time
    //   ...
    //   RestoreReport report = await engine.FinishAsync("run ended");
    //
    // FinishAsync is the only way a run should end: it is safe to call
    // twice, and it is also called when the process exits or crashes.
    public sealed class ScenarioEventEngine
    {
        private readonly SimulatorClient _client;
        private readonly IReadOnlyList<ScenarioEvent> _events;
        private readonly SimulatorRestoreOptions _options;

        // Set by Start(): the run clock and where the events go.
        private Func<double> _clock = () => 0;
        private Action<RunEvent> _sink = _ => { };

        private readonly CancellationTokenSource _cancel = new();

        private readonly object _gate = new();

        // Actions whose request was started, whatever the answer was:
        // after a timeout the simulator may have applied it anyway.
        private readonly List<SimulatorAction> _attempted = new();

        private Task? _scheduler;
        private Task<RestoreReport>? _finish;

        private int _eventNumber;
        private volatile int _sent;
        private volatile int _failed;
        private volatile bool _schedulerDone;
        private volatile bool _schedulerCrashed;

        public ScenarioEventEngine(
            SimulatorClient client,
            IReadOnlyList<ScenarioEvent> events,
            SimulatorRestoreOptions? options = null)
        {
            _client = client;
            _events = events;
            _options = options ?? new SimulatorRestoreOptions();
        }

        public SimulatorPlan? Plan { get; private set; }

        public IReadOnlyList<ScenarioEvent> ScheduledEvents => _events;

        public int Total => _events.Count;

        // Events whose request has been sent and answered.
        public int Sent => _sent;

        // Of those, the ones the simulator did not accept.
        public int Failed => _failed;

        // All events were sent (or the scheduler stopped).
        public bool IsDone => _schedulerDone;

        public bool HasCrashed => _schedulerCrashed;

        public bool IsStarted => _scheduler != null;

        public bool IsFinished => _finish != null;

        // GET /status, nothing else. Can be called again, e.g. after the
        // user confirmed, to take the baseline as late as possible. A
        // failed GET gives a plan that can not run.
        public async Task<SimulatorPlan> PrepareAsync(
            CancellationToken cancellationToken = default)
        {
            StatusResult result = await _client.GetStatusAsync(cancellationToken);

            if (!result.Success || result.Status == null)
            {
                // No baseline, so nothing could be restored: do not run.
                throw new SimulatorUnavailableException(
                    $"Could not read {new Uri(_client.BaseAddress, "status")}: {result.Error}");
            }

            Plan = SimulatorPlan.Build(
                _client.BaseAddress,
                _events,
                result.Status,
                _options);

            return Plan;
        }

        // clock: seconds on the run clock (SimulationData.Elapsed).
        // sink: called on a background thread for every action sent,
        // including the restore at the end.
        public void Start(
            Func<double> clock,
            Action<RunEvent> sink)
        {
            lock (_gate)
            {
                if (_scheduler != null)
                    throw new InvalidOperationException("The event engine is already started.");

                if (Plan is not { CanRun: true })
                    throw new InvalidOperationException("The plan is missing or has errors.");

                if (_finish != null)
                    throw new InvalidOperationException("The event engine is finished.");

                _clock = clock;
                _sink = sink;

                lock (Active)
                    Active.Add(this);

                _scheduler = Task.Run(() => ScheduleAsync(_cancel.Token));
            }
        }

        // -------------------------------------------------------------
        // Scheduling
        // -------------------------------------------------------------

        private async Task ScheduleAsync(CancellationToken token)
        {
            try
            {
                for (int i = 0; i < _events.Count; i++)
                {
                    if (!await WaitUntilAsync(_events[i].TimeSeconds, token))
                        return;

                    double? next = i + 1 < _events.Count
                        ? _events[i + 1].TimeSeconds
                        : null;

                    await SendAsync(_events[i], next);
                }
            }
            catch (Exception ex)
            {
                // Whatever went wrong, the run must not go on as if the
                // rest of the events were sent.
                _schedulerCrashed = true;

                Log.Error($"Simulator event scheduler failed: {ex.Message}");
            }
            finally
            {
                _schedulerDone = true;
            }
        }

        // False when cancelled first. Sleeps for most of the wait and
        // spins for the last 30 ms, because Task.Delay can be 15 ms late.
        private async Task<bool> WaitUntilAsync(
            double seconds,
            CancellationToken token)
        {
            while (true)
            {
                if (token.IsCancellationRequested)
                    return false;

                double remaining = seconds - _clock();

                if (remaining <= 0)
                    return true;

                if (remaining > 0.05)
                {
                    try
                    {
                        await Task.Delay(
                            TimeSpan.FromSeconds(Math.Min(remaining - 0.03, 0.5)),
                            token);
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }
                }
                else
                {
                    SpinWait.SpinUntil(() => _clock() >= seconds, 60);
                }
            }
        }

        private async Task SendAsync(ScenarioEvent scenarioEvent, double? nextEventSeconds)
        {
            SimulatorAction action = scenarioEvent.Action;

            // Counted before the request: after a timeout it may still
            // have been applied.
            lock (_gate)
                _attempted.Add(action);

            double sentS = _clock();
            DateTime sentTime = DateTime.Now;

            // Not cancellable: aborting a POST half way would leave the
            // simulator in an unknown state. The client timeout bounds it.
            SimulatorResponse response = await _client.PostAsync(action);

            double completedS = _clock();

            // What /status says right after, so the events file shows
            // that the simulator really took it. A GET is read-only. It is
            // skipped when the next event is close, to keep that one on time.
            string state = "";

            if (response.Success && (nextEventSeconds == null || nextEventSeconds - _clock() > 0.5))
                state = await ReadStateAsync(action);

            RunEvent runEvent = Record(
                RunEvent.ScenarioSource,
                scenarioEvent.Line,
                action,
                scenarioEvent.TimeSeconds,
                sentS,
                completedS,
                sentTime,
                response,
                state);

            _sent++;

            if (!response.Success)
                _failed++;

            double lateness = runEvent.LatenessS ?? 0;

            string text =
                $"Simulator @{FormatSeconds(scenarioEvent.TimeSeconds)} s: {action.Describe()} " +
                $"-> {response.Summary} (sent at {sentS:F3} s, " +
                $"{lateness * 1000:+0;-0;0} ms vs schedule)";

            if (!response.Success)
                Log.Error(text);
            else if (lateness > 1)
                Log.Warning(text);
            else
                Log.Info(text);
        }

        private async Task<string> ReadStateAsync(SimulatorAction action)
        {
            StatusResult result = await _client.GetStatusAsync();

            if (!result.Success || result.Status == null)
                return $"GET /status failed: {result.Error}";

            SimulatorStatus status = result.Status;

            string value = action switch
            {
                SetFrequency => $"frequencyHz={Show(status.FrequencyHz)}",
                SetVoltage => $"voltageKv={Show(status.VoltageKv)}",
                SetSoc soc => $"soc[{soc.Index}]={Show(status.BessSoc.TryGetValue(soc.Index, out double v) ? v : null)}",
                SetIrradiance => $"irradiance={Show(status.Irradiance)}",
                SetCloudVariability => $"cloudVariability={Show(status.CloudVariability)}",
                SetPvNoise => $"pvNoise={status.PvNoise}",
                SetAuxLoad => $"auxKw={Show(status.AuxKw)} auxKvar={Show(status.AuxKvar)}",
                FaultAction => status.DescribeFaults(),
                _ => "",
            };

            return value.Length > 0 ? "GET /status: " + value : "";
        }

        private RunEvent Record(
            string source,
            int? line,
            SimulatorAction action,
            double? scheduled,
            double sentS,
            double completedS,
            DateTime sentTime,
            SimulatorResponse response,
            string state = "")
        {
            var runEvent = new RunEvent(
                Interlocked.Increment(ref _eventNumber),
                line,
                source,
                action.Describe(),
                $"POST {action.Endpoint} {action.ToJson()}",
                scheduled,
                sentS,
                completedS,
                sentTime,
                response.HttpStatus,
                response.Success,
                state.Length > 0 ? $"{response.Summary}; {state}" : response.Summary);

            _sink(runEvent);

            return runEvent;
        }

        private static string FormatSeconds(double seconds) =>
            seconds.ToString("0.###", CultureInfo.InvariantCulture);

        // -------------------------------------------------------------
        // End of run: restore
        // -------------------------------------------------------------

        // Stops sending, then puts back what the scenario touched:
        // {"action":"clear"} if it injected faults, and the baseline
        // values of the rest. Nothing is sent for something the scenario
        // did not touch, because the simulator is shared. Checks GET
        // /status afterwards. Safe to call more than once, the later
        // calls return the first result.
        public Task<RestoreReport> FinishAsync(
            string reason,
            TimeSpan? verifyTimeout = null)
        {
            lock (_gate)
            {
                // On the thread pool, so a caller that blocks on the task
                // (the window closing) can not deadlock on its own
                // synchronization context.
                TimeSpan verify = verifyTimeout ?? _options.VerifyTimeout;

                _finish ??= Task.Run(() => FinishCoreAsync(reason, verify));

                return _finish;
            }
        }

        private async Task<RestoreReport> FinishCoreAsync(
            string reason,
            TimeSpan verifyTimeout)
        {
            _cancel.Cancel();

            // An event that is in flight is allowed to finish, so the
            // restore comes after it.
            if (_scheduler != null)
            {
                await Task.WhenAny(
                    _scheduler,
                    Task.Delay(_client.Timeout + TimeSpan.FromSeconds(2)));
            }

            lock (Active)
                Active.Remove(this);

            SimulatorAction[] attempted;

            lock (_gate)
                attempted = _attempted.ToArray();

            if (attempted.Length == 0 || Plan == null)
                return RestoreReport.NotNeeded;

            Log.Info($"Restoring the simulator ({reason}).");

            HashSet<string> touched = attempted.Select(a => a.RestoreKey).ToHashSet();

            var actions = new List<string>();
            var problems = new List<string>();

            bool allSucceeded = true;

            // Faults first, so values are not restored under a fault.
            IEnumerable<RestoreItem> items = Plan.Restores
                .Where(r => touched.Contains(r.Key))
                .OrderBy(r => r.Key == "fault" ? 0 : 1);

            foreach (RestoreItem item in items)
            {
                if (item.Action == null)
                {
                    problems.Add(item.Problem ?? item.Description);
                    continue;
                }

                SimulatorResponse? response = null;

                for (int attempt = 1; attempt <= _options.RestoreAttempts; attempt++)
                {
                    double sentS = _clock();
                    DateTime sentTime = DateTime.Now;

                    response = await _client.PostAsync(item.Action);

                    Record(
                        RunEvent.RestoreSource,
                        null,
                        item.Action,
                        null,
                        sentS,
                        _clock(),
                        sentTime,
                        response);

                    if (response.Success)
                        break;

                    Log.Error(
                        $"Restore {item.Action.Describe()} failed " +
                        $"(attempt {attempt}/{_options.RestoreAttempts}): {response.Summary}");

                    if (attempt < _options.RestoreAttempts)
                        await Task.Delay(1000);
                }

                actions.Add($"{item.Action.Describe()} -> {response!.Summary}");

                if (!response.Success)
                {
                    allSucceeded = false;
                    problems.Add($"{item.Description}: {response.Summary}");
                }
            }

            bool verified = await VerifyAsync(items.ToList(), verifyTimeout, problems);

            if (allSucceeded && verified)
                Log.Info("Simulator restored and checked with GET /status.");
            else
                Log.Error("The simulator was NOT fully restored: " + string.Join("; ", problems));

            return new RestoreReport(true, allSucceeded, verified, actions, problems);
        }

        // Polls GET /status until it matches the restored values; a
        // frequency ramp needs a few seconds to finish.
        private async Task<bool> VerifyAsync(
            IReadOnlyList<RestoreItem> items,
            TimeSpan timeout,
            List<string> problems)
        {
            DateTime deadline = DateTime.UtcNow + timeout;

            List<string> mismatches;
            string? error = null;

            while (true)
            {
                StatusResult result = await _client.GetStatusAsync();

                if (result.Success && result.Status != null)
                {
                    error = null;
                    mismatches = Mismatches(items, result.Status);

                    if (mismatches.Count == 0)
                        return true;
                }
                else
                {
                    error = $"GET /status failed: {result.Error}";
                    mismatches = new List<string>();
                }

                if (DateTime.UtcNow >= deadline)
                    break;

                await Task.Delay(1000);
            }

            problems.Add(error ?? "after the restore, /status still shows: " + string.Join("; ", mismatches));

            return false;
        }

        private static List<string> Mismatches(
            IReadOnlyList<RestoreItem> items,
            SimulatorStatus status)
        {
            var list = new List<string>();

            foreach (RestoreItem item in items)
            {
                switch (item.Action)
                {
                    case SetFrequency f when !Near(status.FrequencyHz, f.Hz, 0.05):
                        list.Add($"frequency {Show(status.FrequencyHz)} Hz (expected {f.Hz})");
                        break;

                    case SetVoltage v when !Near(status.VoltageKv, v.Kv, 0.05):
                        list.Add($"voltage {Show(status.VoltageKv)} kV (expected {v.Kv})");
                        break;

                    case SetSoc s:
                        double? soc = status.BessSoc.TryGetValue(s.Index, out double value) ? value : null;

                        if (!Near(soc, s.Percent, 0.5))
                            list.Add($"SoC {s.Index} {Show(soc)} % (expected {s.Percent})");

                        break;

                    case SetIrradiance i when !Near(status.Irradiance, i.Percent, 0.5):
                        list.Add($"irradiance {Show(status.Irradiance)} % (expected {i.Percent})");
                        break;

                    case SetCloudVariability c when !Near(status.CloudVariability, c.Percent, 0.5):
                        list.Add($"cloud variability {Show(status.CloudVariability)} (expected {c.Percent})");
                        break;

                    case SetPvNoise n when status.PvNoise != n.Enabled:
                        list.Add($"PV noise {status.PvNoise} (expected {n.Enabled})");
                        break;

                    case SetAuxLoad a when !Near(status.AuxKw, a.Kw, 0.5) || !Near(status.AuxKvar, a.Kvar, 0.5):
                        list.Add($"aux {Show(status.AuxKw)} kW / {Show(status.AuxKvar)} kvar (expected {a.Kw} / {a.Kvar})");
                        break;

                    case FaultClear when status.FaultsActive != 0:
                        list.Add($"faults still active: {status.DescribeFaults()}");
                        break;
                }
            }

            return list;
        }

        private static bool Near(double? actual, double expected, double tolerance) =>
            actual is double value && Math.Abs(value - expected) <= tolerance;

        private static string Show(double? value) =>
            value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "?";

        // -------------------------------------------------------------
        // If the process ends without a normal Stop
        // -------------------------------------------------------------

        private static readonly List<ScenarioEventEngine> Active = new();

        static ScenarioEventEngine()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreActive("process exit");

            // Runs before the runtime tears the process down.
            AppDomain.CurrentDomain.UnhandledException += (_, _) =>
                RestoreActive("unhandled exception");
        }

        // Last chance, with a short verification so shutdown is not held
        // up for long.
        private static void RestoreActive(string reason)
        {
            ScenarioEventEngine[] engines;

            lock (Active)
                engines = Active.ToArray();

            foreach (ScenarioEventEngine engine in engines)
            {
                try
                {
                    engine.FinishAsync(reason, TimeSpan.FromSeconds(5))
                        .Wait(TimeSpan.FromSeconds(30));
                }
                catch
                {
                    // Nothing more can be done at this point.
                }
            }
        }
    }

    // GET /status failed before the run, so nothing was sent.
    public sealed class SimulatorUnavailableException : Exception
    {
        public SimulatorUnavailableException(string message)
            : base(message)
        {
        }
    }
}
