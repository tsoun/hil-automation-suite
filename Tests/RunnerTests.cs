using System.Text.Json;
using HilAutomationSuite.Runner;
using Xunit;

namespace HilAutomationSuite.Tests
{
    public class CriteriaTests
    {
        private static StepResult Step(
            int number,
            double mean,
            double? sigma,
            double? overshoot,
            bool applicable = true) =>
            new(number, 0, 30, 0, 500, 100, applicable, 1, 2, 3, overshoot, null, mean, 3, 30, true, sigma);

        private static RunCriteria T01() =>
            RunCriteria.Load(Path.Combine(AppContext.BaseDirectory, "T01.json"));

        [Fact]
        public void The_T01_file_has_the_limits_of_the_task()
        {
            RunCriteria criteria = T01();

            Assert.Equal(11, criteria.MinSteps);
            Assert.Equal(50, criteria.ToleranceKw);

            CriteriaRule mean = criteria.Rules.Single(r => r.Metric == "meanErrorKw");
            CriteriaRule sigma = criteria.Rules.Single(r => r.Metric == "stdDevKw");
            CriteriaRule overshoot = criteria.Rules.Single(r => r.Metric == "overshootKw");

            Assert.Equal(("<", 1.0, true), (mean.Op, mean.Limit, mean.Abs));
            Assert.Equal(("<=", 5.0, false), (sigma.Op, sigma.Limit, sigma.Abs));
            Assert.Equal(("<", 50.0, false), (overshoot.Op, overshoot.Limit, overshoot.Abs));
        }

        [Fact]
        public void Limits_are_checked_at_the_boundaries()
        {
            RunCriteria criteria = RunCriteria.Load(Path.Combine(AppContext.BaseDirectory, "T01.json"));

            // 11 steps, all inside the limits.
            var good = Enumerable.Range(1, 11).Select(i => Step(i, -0.99, 5.0, 49.9)).ToList();

            Assert.True(criteria.Evaluate(good).Passed);

            // Mean error: strictly below 1 kW, in either direction.
            Assert.False(criteria.Evaluate(Replace(good, Step(3, 1.0, 1, 1))).Passed);
            Assert.False(criteria.Evaluate(Replace(good, Step(3, -1.0, 1, 1))).Passed);

            // Sigma: up to and including 5 kW.
            Assert.False(criteria.Evaluate(Replace(good, Step(3, 0, 5.01, 1))).Passed);

            // Overshoot: strictly below 50 kW.
            Assert.False(criteria.Evaluate(Replace(good, Step(3, 0, 1, 50.0))).Passed);

            // Too few steps.
            Assert.False(criteria.Evaluate(good.Take(10).ToList()).Passed);
        }

        private static List<StepResult> Replace(List<StepResult> steps, StepResult step)
        {
            var copy = steps.ToList();

            copy[step.Number - 1] = step;

            return copy;
        }

        [Fact]
        public void A_step_too_small_for_overshoot_passes_but_a_missing_value_in_a_real_step_fails()
        {
            RunCriteria criteria = T01();

            var steps = Enumerable.Range(1, 11).Select(i => Step(i, 0, 1, 0)).ToList();

            steps[0] = Step(1, 0, 1, null, applicable: false);

            Assert.True(criteria.Evaluate(steps).Passed);

            // The output never settled: the overshoot is undefined, which fails.
            steps[1] = Step(2, 0, 1, null, applicable: true);

            CriteriaResult result = criteria.Evaluate(steps);

            Assert.False(result.Passed);
            Assert.Contains("did not settle", result.Failures.Single().Note);
        }

        [Fact]
        public void Bad_criteria_files_are_reported_clearly()
        {
            string path = Path.GetTempFileName();

            try
            {
                File.WriteAllText(path, """{"rules":[{"metric":"speed","op":"<","limit":1}]}""");

                Assert.Contains("unknown metric \"speed\"", Assert.Throws<CriteriaException>(() => RunCriteria.Load(path)).Message);

                File.WriteAllText(path, """{"rules":[{"metric":"meanErrorKw","op":"=","limit":1}]}""");

                Assert.Contains("operator", Assert.Throws<CriteriaException>(() => RunCriteria.Load(path)).Message);

                File.WriteAllText(path, "{ not json");

                Assert.Contains("not valid criteria JSON", Assert.Throws<CriteriaException>(() => RunCriteria.Load(path)).Message);

                File.WriteAllText(path, "{}");

                Assert.Contains("no rules", Assert.Throws<CriteriaException>(() => RunCriteria.Load(path)).Message);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    // The runner against a fake POI (Modbus), a fake EMS (IEC-104) and a
    // fake simulator, all on localhost. Nothing here touches the lab.
    [Collection("runner")]
    public class RunnerEndToEndTests : IDisposable
    {
        private readonly FakePlant _plant = new();
        private readonly FakeModbus _modbus;
        private readonly FakeIec _iec;
        private readonly FakeSimulator _sim = new();
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "hil_" + Guid.NewGuid().ToString("N"));

        public RunnerEndToEndTests()
        {
            _plant.NoiseKw = 0.2;

            _modbus = new FakeModbus(_plant);
            _iec = new FakeIec(_plant);

            Directory.CreateDirectory(_folder);

            File.WriteAllText(Path.Combine(_folder, "settings.json"), "{}");

            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "T01.json"),
                Path.Combine(_folder, "T01.json"));
        }

        public void Dispose()
        {
            _modbus.Dispose();
            _iec.Dispose();
            _sim.Dispose();

            // HIL_TEST_KEEP=1 keeps the files, to look at them.
            if (Environment.GetEnvironmentVariable("HIL_TEST_KEEP") == "1")
            {
                Console.Error.WriteLine($"kept: {_folder}");
                return;
            }

            try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
        }

        private string[] Args(string scenario, params string[] more)
        {
            string path = Path.Combine(_folder, "scenario.txt");

            File.WriteAllText(path, scenario);

            return new[]
            {
                path,
                "--settings", Path.Combine(_folder, "settings.json"),
                "--output", Path.Combine(_folder, "out"),
                "--name", "run",
                "--iec-ip", "127.0.0.1", "--iec-port", _iec.Port.ToString(),
                "--modbus-ip", "127.0.0.1", "--modbus-port", _modbus.Port.ToString(),
                "--sim-ip", "127.0.0.1", "--sim-port", _sim.Port.ToString(),
                "--sim-timeout", "2",
                "--tail", "1",
                "--startup-timeout", "8",
            }.Concat(more).ToArray();
        }

        private static async Task<(int Exit, string Output)> Run(string[] args)
        {
            TextWriter original = Console.Out;
            TextWriter originalError = Console.Error;

            var output = new StringWriter();

            Console.SetOut(output);
            Console.SetError(output);

            try
            {
                int exit = await Program.Main(args);

                return (exit, output.ToString());
            }
            finally
            {
                Console.SetOut(original);
                Console.SetError(originalError);
            }
        }

        private JsonElement Result()
        {
            using JsonDocument document = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(_folder, "out", "run_result.json")));

            return document.RootElement.Clone();
        }

        // ---- a full run: setpoints, events, criteria, restore ---------

        [Fact]
        public async Task A_staircase_with_events_passes_and_records_everything()
        {
            string scenario =
                "0.5 4\n1.0 4\n0 4\n" +
                "@6 irradiance 40\n" +
                "@8 fault meter 504u3 NoAnswer\n" +
                "@10 fault clear\n";

            _sim.Irradiance = 93;

            var (exit, output) = await Run(Args(scenario, "--confirm", "--criteria", Path.Combine(_folder, "T01.json"), "--tolerance", "50"));

            // The criteria file wants 11 steps and there are 3, so it fails
            // on that alone; everything else must be fine.
            Assert.Equal(ExitCode.CriteriaFailed, exit);
            Assert.Contains("at least 11 are required", output);

            JsonElement result = Result();

            Assert.Equal("FAIL", result.GetProperty("verdict").GetString());
            Assert.Empty(result.GetProperty("errors").EnumerateArray());

            // CSV: the columns are the existing ones, in the same order.
            string[] csv = File.ReadAllLines(Path.Combine(_folder, "out", "run.csv"));

            Assert.Equal("timestamp,time_s,setpoint_kW,output_kW,setpoint_sent_s", csv[0]);
            Assert.True(csv.Length > 20);

            // Three setpoints reached the fake EMS, in MW and in order.
            Assert.Equal(new[] { 0.5, 1.0, 0.0 }, _plant.SetpointsReceived.Select(s => s.Mw));
            Assert.Equal(3, result.GetProperty("setpoints").GetArrayLength());

            // The simulator saw the events in order, at real times near the
            // schedule, and the restore put things back.
            var events = result.GetProperty("events").EnumerateArray().ToList();

            var scenarioEvents = events.Where(e => e.GetProperty("source").GetString() == "scenario").ToList();

            Assert.Equal(3, scenarioEvents.Count);

            foreach (JsonElement e in scenarioEvents)
            {
                double scheduled = e.GetProperty("scheduledS").GetDouble();
                double sent = e.GetProperty("sentS").GetDouble();

                Assert.InRange(sent - scheduled, 0, 0.5);
                Assert.Equal(200, e.GetProperty("httpStatus").GetInt32());
                Assert.True(e.GetProperty("ok").GetBoolean());
            }

            Assert.Equal(93, _sim.Irradiance);
            Assert.Equal("Normal", _sim.MeterModes["504u3"]);
            Assert.Equal(0, _sim.FaultsActive);

            // The status was checked after the fault event.
            Assert.Contains(
                scenarioEvents,
                e => e.GetProperty("result").GetString()!.Contains("meter 504u3=NoAnswer"));

            // The events file sits next to the CSV and has the real times.
            List<RunEvent> loaded = EventCsv.LoadFor(Path.Combine(_folder, "out", "run.csv"));

            Assert.Equal(scenarioEvents.Count + events.Count(e => e.GetProperty("source").GetString() == "restore"), loaded.Count);

            // Each step lists the events that went out during it.
            var steps = result.GetProperty("steps").EnumerateArray().ToList();

            Assert.Equal(3, steps.Count);
            Assert.Equal(3, steps.Sum(s => s.GetProperty("events").GetArrayLength()));

            Assert.True(result.GetProperty("simulator").GetProperty("restoreOk").GetBoolean());
        }

        [Fact]
        public async Task A_run_without_events_passes_when_the_criteria_are_met()
        {
            string criteria = Path.Combine(_folder, "easy.json");

            File.WriteAllText(criteria, """
                {"name":"easy","toleranceKw":50,"minSteps":2,"rules":[
                  {"metric":"meanErrorKw","abs":true,"op":"<","limit":1.0},
                  {"metric":"stdDevKw","op":"<=","limit":5.0},
                  {"metric":"overshootKw","op":"<","limit":50.0}]}
                """);

            var (exit, output) = await Run(Args("0.5 4\n0 4\n", "--criteria", criteria));

            Assert.True(exit == ExitCode.Pass, output);

            Assert.Equal("PASS", Result().GetProperty("verdict").GetString());
            Assert.Empty(_sim.Requests);

            // IEC was reconnected for every setpoint, like with the lab simulator.
            Assert.True(_iec.Connections >= 2);
        }

        [Fact]
        public async Task A_criterion_that_is_not_met_fails_with_exit_code_1()
        {
            string criteria = Path.Combine(_folder, "hard.json");

            // The fake has +-2 kW of noise, so sigma <= 0.01 kW can not hold.
            File.WriteAllText(criteria, """
                {"name":"hard","rules":[{"metric":"stdDevKw","op":"<=","limit":0.01}]}
                """);

            var (exit, output) = await Run(Args("0.5 4\n0 4\n", "--criteria", criteria));

            Assert.Equal(ExitCode.CriteriaFailed, exit);
            Assert.Contains("FAIL step", output);
            Assert.Equal("FAIL", Result().GetProperty("verdict").GetString());
        }

        // ---- events only: no IEC-104 ----------------------------------

        [Fact]
        public async Task An_events_only_scenario_sends_no_setpoint()
        {
            var (exit, output) = await Run(Args("@1 fault meter 504u3 NoAnswer\n@3 fault clear\n", "--confirm"));

            Assert.True(exit == ExitCode.Pass, output);

            Assert.Equal(0, _iec.Connections);
            Assert.Empty(_plant.SetpointsReceived);

            // The sequence the task asks for: fault, clear, then the restore.
            string[] bodies = _sim.Posts.Select(p => p.Body).ToArray();

            Assert.Equal("""{"action":"meter","meter":"504u3","mode":"NoAnswer"}""", bodies[0]);
            Assert.Equal("""{"action":"clear"}""", bodies[1]);
            Assert.Equal("""{"action":"clear"}""", bodies[2]);
            Assert.Equal(3, bodies.Length);

            Assert.Equal(0, _sim.FaultsActive);
        }

        // ---- the safety rules -----------------------------------------

        [Fact]
        public async Task Events_without_confirm_send_nothing()
        {
            var (exit, output) = await Run(Args("@1 fault meter 504u3 NoAnswer\n"));

            Assert.Equal(ExitCode.Usage, exit);
            Assert.Contains("--confirm is missing", output);
            Assert.Contains("POST /fault", output);

            Assert.All(_sim.Requests, r => Assert.Equal("GET", r.Method));
            Assert.Equal(0, _iec.Connections);
            Assert.False(File.Exists(Path.Combine(_folder, "out", "run.csv")));
        }

        [Fact]
        public async Task Dry_run_shows_the_plan_and_sends_nothing()
        {
            var (exit, output) = await Run(Args("0.5 4\n@1 irradiance 40\n", "--dry-run"));

            Assert.Equal(ExitCode.Pass, exit);
            Assert.Contains("--dry-run: nothing was sent", output);
            Assert.Contains("irradiance back to 100 %", output);

            Assert.All(_sim.Requests, r => Assert.Equal("GET", r.Method));
            Assert.Equal(0, _iec.Connections);
        }

        [Fact]
        public async Task A_simulator_that_is_not_reachable_stops_before_anything_is_sent()
        {
            _sim.Dispose();

            var (exit, output) = await Run(Args("@1 fault clear\n", "--confirm"));

            Assert.Equal(ExitCode.RunFailed, exit);
            Assert.Contains("Nothing was sent", output);
            Assert.Equal(0, _iec.Connections);
        }

        [Fact]
        public async Task An_event_the_simulator_refuses_is_an_error_and_is_still_restored()
        {
            _sim.FailPath = "/set-pv-irradiance";

            var (exit, _) = await Run(Args("@1 irradiance 40\n@2 fault meter 504u3 NoAnswer\n", "--confirm"));

            Assert.Equal(ExitCode.RunFailed, exit);

            JsonElement result = Result();

            Assert.Equal("ERROR", result.GetProperty("verdict").GetString());
            Assert.Contains("not accepted", result.GetProperty("errors")[0].GetString());

            // The fault that did go out was cleared.
            Assert.Equal(0, _sim.FaultsActive);
        }

        [Fact]
        public async Task A_simulator_that_can_not_be_restored_gives_exit_code_4()
        {
            // The fault event is the only POST that works.
            _sim.FailAfterPosts = 1;

            var (exit, output) = await Run(Args("@1 fault meter 504u3 NoAnswer\n@2.5 fault clear\n", "--confirm"));

            Assert.Equal(ExitCode.RestoreFailed, exit);
            Assert.Contains("NOT restored", output);

            JsonElement simulator = Result().GetProperty("simulator");

            Assert.False(simulator.GetProperty("restoreOk").GetBoolean());
            Assert.NotEmpty(simulator.GetProperty("restoreProblems").EnumerateArray());
        }

        [Fact]
        public async Task An_interrupted_run_restores_the_simulator()
        {
            string path = Path.Combine(_folder, "scenario.txt");

            File.WriteAllText(path, "@1 fault meter 504u3 NoAnswer\n@60 fault clear\n");

            var options = RunnerOptions.Parse(Args(File.ReadAllText(path), "--confirm"));

            Assert.True(ScenarioParser.TryParse(File.ReadAllText(path), out ScenarioDefinition scenario, out _));

            var settings = new RunnerSettings(
                "127.0.0.1", _iec.Port, 1, 50943,
                "127.0.0.1", _modbus.Port, 0, 10126,
                "127.0.0.1", _sim.Port, TimeSpan.FromSeconds(2), 50);

            var runner = new ScenarioRunner(options, settings, scenario, null, new StringWriter());

            var (stop, engine) = await runner.PrepareAsync();

            Assert.Null(stop);

            using var cancel = new CancellationTokenSource();

            Task<int> run = runner.RunAsync(engine, cancel.Token);

            // Wait until the fault is in, then press "Ctrl+C".
            while (_sim.FaultsActive == 0)
                await Task.Delay(50);

            cancel.Cancel();

            int exit = await run;

            Assert.Equal(ExitCode.RunFailed, exit);
            Assert.Equal(0, _sim.FaultsActive);
            Assert.Contains("Interrupted", Result().GetProperty("errors")[0].GetString());
        }

        // ---- bad input ------------------------------------------------

        [Fact]
        public async Task A_bad_scenario_line_gives_exit_code_2_with_the_line_number()
        {
            var (exit, output) = await Run(Args("0.5 10\n@x fault clear\n"));

            Assert.Equal(ExitCode.Usage, exit);
            Assert.Contains("Line 2", output);
            Assert.Empty(_sim.Requests);
        }

        [Fact]
        public async Task Usage_errors()
        {
            Assert.Equal(ExitCode.Usage, (await Run(new string[0])).Exit);
            Assert.Equal(ExitCode.Usage, (await Run(new[] { "x.txt", "--nope" })).Exit);
            Assert.Equal(ExitCode.Usage, (await Run(new[] { Path.Combine(_folder, "missing.txt") })).Exit);
            Assert.Equal(ExitCode.Pass, (await Run(new[] { "--help" })).Exit);
        }
    }
}
