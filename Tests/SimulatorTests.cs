using System.Diagnostics;
using Xunit;

namespace HilAutomationSuite.Tests
{
    public class SimulatorClientTests
    {
        private static SimulatorClient Client(FakeSimulator sim, double timeoutSeconds = 3) =>
            new("127.0.0.1", sim.Port, TimeSpan.FromSeconds(timeoutSeconds));

        [Fact]
        public async Task Success_needs_http_200_and_status_success()
        {
            using var sim = new FakeSimulator();
            using var client = Client(sim);

            SimulatorResponse response = await client.PostAsync(new SetIrradiance(40));

            Assert.True(response.Success);
            Assert.Equal(200, response.HttpStatus);
            Assert.Equal(40, sim.Irradiance);

            FakeSimulator.Request post = Assert.Single(sim.Posts);
            Assert.Equal("/set-pv-irradiance", post.Path);
            Assert.Equal("""{"irradiance":40}""", post.Body);
        }

        [Fact]
        public async Task Http_500_is_a_failure_with_the_body()
        {
            using var sim = new FakeSimulator { FailPath = "/set-pv-irradiance" };
            using var client = Client(sim);

            SimulatorResponse response = await client.PostAsync(new SetIrradiance(40));

            Assert.False(response.Success);
            Assert.Equal(500, response.HttpStatus);
            Assert.Contains("injected failure", response.Error);
            Assert.StartsWith("HTTP 500:", response.Summary);
        }

        [Fact]
        public async Task A_200_without_success_is_a_failure()
        {
            using var sim = new FakeSimulator { AnswerNotSuccess = true };
            using var client = Client(sim);

            SimulatorResponse response = await client.PostAsync(new SetIrradiance(40));

            Assert.False(response.Success);
            Assert.Equal(200, response.HttpStatus);
            Assert.Contains("status is \"error\"", response.Error);
        }

        [Fact]
        public async Task A_missing_field_in_the_simulator_gives_500()
        {
            // The fake, like the real simulator, answers 500 for a body
            // without a required field; the client reports it.
            using var sim = new FakeSimulator();
            using var http = new HttpClient();

            HttpResponseMessage response = await http.PostAsync(
                $"http://127.0.0.1:{sim.Port}/set-soc",
                new StringContent("""{"socIndex":1}""", System.Text.Encoding.UTF8, "application/json"));

            Assert.Equal(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);
        }

        [Fact]
        public async Task A_slow_answer_times_out()
        {
            using var sim = new FakeSimulator { PostDelay = TimeSpan.FromSeconds(2) };
            using var client = Client(sim, timeoutSeconds: 0.3);

            var stopwatch = Stopwatch.StartNew();

            SimulatorResponse response = await client.PostAsync(new SetIrradiance(40));

            Assert.False(response.Success);
            Assert.Null(response.HttpStatus);
            Assert.Contains("timeout", response.Error);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1.5));
        }

        [Fact]
        public async Task Connection_refused_is_a_failure_not_an_exception()
        {
            var sim = new FakeSimulator();
            int port = sim.Port;
            sim.Dispose();

            using var client = new SimulatorClient("127.0.0.1", port, TimeSpan.FromSeconds(2));

            SimulatorResponse response = await client.PostAsync(new SetIrradiance(40));

            Assert.False(response.Success);
            Assert.Null(response.HttpStatus);

            StatusResult status = await client.GetStatusAsync();

            Assert.False(status.Success);
        }

        [Fact]
        public async Task An_invalid_action_is_never_sent()
        {
            using var sim = new FakeSimulator();
            using var client = Client(sim);

            SimulatorResponse response = await client.PostAsync(new SetFrequency(495));

            Assert.False(response.Success);
            Assert.Contains("invalid action", response.Error);
            Assert.Empty(sim.Requests);
        }

        [Fact]
        public async Task Status_is_read_with_get_only()
        {
            using var sim = new FakeSimulator { Soc = 61.5 };
            using var client = Client(sim);

            StatusResult result = await client.GetStatusAsync();

            Assert.True(result.Success);
            Assert.Equal(50, result.Status!.FrequencyHz);
            Assert.Equal(20, result.Status.VoltageKv);
            Assert.Equal(61.5, result.Status.BessSoc[1]);
            Assert.Equal("Normal", result.Status.MeterMode("504u3"));
            Assert.Equal(0, result.Status.FaultsActive);

            FakeSimulator.Request request = Assert.Single(sim.Requests);
            Assert.Equal("GET", request.Method);
        }

        [Fact]
        public void The_real_status_shape_is_understood()
        {
            // Copy of the structure of a real GET /status.
            const string json = """
            {"kpi":{"voltageKv":20,"frequencyHz":50,"soc":57.1,"auxKw":50,"auxKvar":3},
             "irradiance":100,"cloudVariability":0,"pvNoise":true,
             "faults":{"active":1,"smartLogger":{"mode":"Normal","delayMs":0},
               "meterUnits":[{"key":"504u0","mode":"Normal"},{"key":"504u3","mode":"NoAnswer"}],
               "forwardDelayMs":0,"cb1Open":false,"cb2Open":false,
               "devices":[{"unit":1,"name":"PV 1","commLost":false,"tripped":false},
                          {"unit":2,"name":"PV 2","commLost":true,"tripped":false}]},
             "bess":[{"index":1,"unit":8,"soc":57.14}]}
            """;

            SimulatorStatus status = SimulatorStatus.Parse(json);

            Assert.Equal(57.14, status.BessSoc[1]);
            Assert.Equal("NoAnswer", status.MeterMode("504u3"));
            Assert.Equal(1, status.FaultsActive);
            Assert.Equal(true, status.PvNoise);
            Assert.Contains("meter 504u3=NoAnswer", status.DescribeFaults());
            Assert.Contains("unit 2 (PV 2): commLost", status.DescribeFaults());
        }
    }

    public class ScenarioEventEngineTests
    {
        private sealed class Harness : IDisposable
        {
            public readonly FakeSimulator Sim = new();
            public readonly SimulatorClient Client;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public readonly List<RunEvent> Events = new();
            public ScenarioEventEngine Engine = null!;

            public Harness(string scenario, SimulatorRestoreOptions? options = null)
            {
                Client = new SimulatorClient("127.0.0.1", Sim.Port, TimeSpan.FromSeconds(2));

                Assert.True(ScenarioParser.TryParse(scenario, out ScenarioDefinition def, out string error), error);

                Engine = new ScenarioEventEngine(
                    Client,
                    def.Events,
                    options ?? new SimulatorRestoreOptions
                    {
                        VerifyTimeout = TimeSpan.FromSeconds(3),
                    });
            }

            public async Task<SimulatorPlan> PrepareAndStart()
            {
                SimulatorPlan plan = await Engine.PrepareAsync();

                Clock.Restart();

                Engine.Start(
                    () => Clock.Elapsed.TotalSeconds,
                    e => { lock (Events) Events.Add(e); });

                return plan;
            }

            public async Task WaitDone(double seconds = 5)
            {
                var timeout = Stopwatch.StartNew();

                while (!Engine.IsDone)
                {
                    Assert.True(timeout.Elapsed.TotalSeconds < seconds, "the events did not finish");

                    await Task.Delay(20);
                }
            }

            public void Dispose()
            {
                Client.Dispose();
                Sim.Dispose();
            }
        }

        [Fact]
        public async Task Events_go_out_at_their_time_and_the_real_time_is_recorded()
        {
            using var h = new Harness("@0.3 irradiance 40\n@0.6 fault meter 504u3 NoAnswer\n");

            await h.PrepareAndStart();
            await h.WaitDone();

            Assert.Equal(2, h.Engine.Sent);
            Assert.Equal(0, h.Engine.Failed);

            RunEvent first = h.Events[0];
            RunEvent second = h.Events[1];

            Assert.Equal(RunEvent.ScenarioSource, first.Source);
            Assert.Equal(1, first.Line);
            Assert.Equal(0.3, first.ScheduledS);
            Assert.Equal(0.6, second.ScheduledS);

            // Never early, and close to the schedule.
            Assert.InRange(first.SentS, 0.3, 0.45);
            Assert.InRange(second.SentS, 0.6, 0.75);
            Assert.True(first.CompletedS >= first.SentS);
            Assert.Equal(200, first.HttpStatus);
            Assert.True(first.Success);
            Assert.Equal("POST /set-pv-irradiance {\"irradiance\":40}", first.Request);

            Assert.Equal(40, h.Sim.Irradiance);
            Assert.Equal("NoAnswer", h.Sim.MeterModes["504u3"]);
        }

        [Fact]
        public async Task Finish_clears_faults_and_puts_back_only_what_was_touched()
        {
            using var h = new Harness(
                "@0.1 irradiance 40\n@0.2 fault meter 504u3 NoAnswer\n@0.3 soc 1 80\n");

            h.Sim.Irradiance = 93;
            h.Sim.Soc = 57.14;
            h.Sim.AuxKw = 77; // never touched by the scenario

            await h.PrepareAndStart();
            await h.WaitDone();

            Assert.Equal(40, h.Sim.Irradiance);
            Assert.Equal(80, h.Sim.Soc);

            RestoreReport report = await h.Engine.FinishAsync("test");

            Assert.True(report.Needed);
            Assert.True(report.RequestsSucceeded);
            Assert.True(report.Verified);
            Assert.True(report.Ok);

            Assert.Equal(93, h.Sim.Irradiance);
            Assert.Equal(57.14, h.Sim.Soc);
            Assert.Equal("Normal", h.Sim.MeterModes["504u3"]);
            Assert.Equal(0, h.Sim.FaultsActive);

            string[] paths = h.Sim.Posts.Select(p => p.Path).ToArray();

            Assert.DoesNotContain("/set-aux-load", paths);
            Assert.DoesNotContain("/set-freq", paths);

            // The clear comes first and is the documented body.
            FakeSimulator.Request firstRestore = h.Sim.Posts.Skip(3).First();
            Assert.Equal("/fault", firstRestore.Path);
            Assert.Equal("""{"action":"clear"}""", firstRestore.Body);

            Assert.Equal(3, h.Events.Count(e => e.Source == RunEvent.ScenarioSource));
            Assert.Equal(3, h.Events.Count(e => e.Source == RunEvent.RestoreSource));
        }

        [Fact]
        public async Task The_status_shows_the_fault_and_then_the_restore()
        {
            using var h = new Harness("@0.1 fault meter 504u3 NoAnswer\n");

            await h.PrepareAndStart();
            await h.WaitDone();

            StatusResult during = await h.Client.GetStatusAsync();

            Assert.Equal("NoAnswer", during.Status!.MeterMode("504u3"));
            Assert.Equal(1, during.Status.FaultsActive);

            RestoreReport report = await h.Engine.FinishAsync("test");

            StatusResult after = await h.Client.GetStatusAsync();

            Assert.True(report.Ok);
            Assert.Equal("Normal", after.Status!.MeterMode("504u3"));
            Assert.Equal(0, after.Status.FaultsActive);
        }

        [Fact]
        public async Task Stopping_early_skips_the_later_events_and_restores_the_sent_ones()
        {
            using var h = new Harness("@0.1 irradiance 40\n@30 fault meter 504u3 NoAnswer\n");

            await h.PrepareAndStart();

            while (h.Engine.Sent < 1)
                await Task.Delay(20);

            RestoreReport report = await h.Engine.FinishAsync("Stop");

            Assert.True(report.Ok);
            Assert.Equal(1, h.Engine.Sent);
            Assert.Equal(100, h.Sim.Irradiance);

            // The fault event was never sent, so no clear either: the
            // simulator is shared and nothing was injected.
            Assert.DoesNotContain(h.Sim.Posts, p => p.Path == "/fault");
        }

        [Fact]
        public async Task Nothing_is_sent_when_no_event_was_reached()
        {
            using var h = new Harness("@30 irradiance 40\n");

            await h.PrepareAndStart();

            RestoreReport report = await h.Engine.FinishAsync("Stop");

            Assert.False(report.Needed);
            Assert.True(report.Ok);
            Assert.Empty(h.Sim.Posts);
        }

        [Fact]
        public async Task A_failed_event_is_recorded_and_still_restored()
        {
            using var h = new Harness("@0.1 irradiance 40\n");

            h.Sim.FailPath = "/set-pv-irradiance";

            await h.PrepareAndStart();
            await h.WaitDone();

            Assert.Equal(1, h.Engine.Failed);
            Assert.False(h.Events[0].Success);
            Assert.Equal(500, h.Events[0].HttpStatus);

            RestoreReport report = await h.Engine.FinishAsync("test");

            Assert.True(report.Ok);
            Assert.Equal(100, h.Sim.Irradiance);
        }

        [Fact]
        public async Task A_failing_restore_is_retried_and_reported_when_it_keeps_failing()
        {
            using (var h = new Harness("@0.1 fault meter 504u3 NoAnswer\n"))
            {
                await h.PrepareAndStart();
                await h.WaitDone();

                h.Sim.FailPath = "/fault"; // fails once

                RestoreReport report = await h.Engine.FinishAsync("test");

                Assert.True(report.Ok);
                Assert.Equal(2, h.Events.Count(e => e.Source == RunEvent.RestoreSource));
            }

            using (var h = new Harness(
                "@0.1 fault meter 504u3 NoAnswer\n",
                new SimulatorRestoreOptions
                {
                    RestoreAttempts = 1,
                    VerifyTimeout = TimeSpan.FromSeconds(1),
                }))
            {
                await h.PrepareAndStart();
                await h.WaitDone();

                h.Sim.FailPath = "/fault";

                RestoreReport report = await h.Engine.FinishAsync("test");

                Assert.False(report.Ok);
                Assert.False(report.RequestsSucceeded);
                Assert.False(report.Verified);
                Assert.NotEmpty(report.Problems);
            }
        }

        [Fact]
        public async Task Finish_can_be_called_twice()
        {
            using var h = new Harness("@0.1 irradiance 40\n");

            await h.PrepareAndStart();
            await h.WaitDone();

            Task<RestoreReport> a = h.Engine.FinishAsync("one");
            Task<RestoreReport> b = h.Engine.FinishAsync("two");

            Assert.Same(a, b);

            await a;

            Assert.Equal(1, h.Sim.Posts.Count(p => p.Path == "/set-pv-irradiance" && p.Body.Contains("100")));
        }

        [Fact]
        public async Task The_run_does_not_start_when_status_can_not_be_read()
        {
            using var h = new Harness("@0.1 irradiance 40\n");

            h.Sim.Dispose();

            await Assert.ThrowsAsync<SimulatorUnavailableException>(() => h.Engine.PrepareAsync());

            Assert.Throws<InvalidOperationException>(() => h.Engine.Start(() => 0, _ => { }));
        }

        [Fact]
        public async Task The_plan_lists_events_restores_and_warnings()
        {
            using var h = new Harness(
                "@5 irradiance 40\n@6 fault clear\n@7 working 1 off\n");

            h.Sim.ForeignFaults = 2;

            SimulatorPlan plan = await h.Engine.PrepareAsync();

            Assert.True(plan.CanRun);
            Assert.Contains(plan.Warnings, w => w.Contains("already reports 2 active fault"));
            Assert.Contains(plan.Warnings, w => w.Contains("working 1"));

            string text = plan.ToText();

            Assert.Contains("POST /set-pv-irradiance {\"irradiance\":40}", text);
            Assert.Contains("irradiance back to 100 %", text);
            Assert.Contains("{\"action\":\"clear\"}", text);
            Assert.Empty(h.Sim.Posts);
        }

        [Fact]
        public async Task A_restore_that_is_not_possible_blocks_the_run()
        {
            using var h = new Harness("@5 soc 3 50\n");

            SimulatorPlan plan = await h.Engine.PrepareAsync();

            Assert.False(plan.CanRun);
            Assert.Contains("SoC of BESS 3", plan.Errors.Single());
            Assert.Throws<InvalidOperationException>(() => h.Engine.Start(() => 0, _ => { }));
        }

        [Fact]
        public async Task Preparing_only_reads()
        {
            using var h = new Harness("@5 irradiance 40\n@6 fault meter 504u3 NoAnswer\n");

            await h.Engine.PrepareAsync();
            await h.Engine.PrepareAsync();

            Assert.All(h.Sim.Requests, r => Assert.Equal("GET", r.Method));
        }
    }

    public class EventCsvTests
    {
        [Fact]
        public void Events_survive_a_round_trip_and_sit_next_to_the_run_csv()
        {
            string folder = Path.Combine(Path.GetTempPath(), "hil_" + Guid.NewGuid().ToString("N"));

            try
            {
                string runCsv = Path.Combine(folder, "HilAutomationSuite_20261130_120000.csv");

                string path = EventCsv.SidecarPath(runCsv);

                Assert.Equal(
                    Path.Combine(folder, "HilAutomationSuite_20261130_120000_events.csv"),
                    path);

                var sent = new RunEvent(
                    1, 4, RunEvent.ScenarioSource,
                    "fault meter 504u3 NoAnswer",
                    "POST /fault {\"action\":\"meter\",\"meter\":\"504u3\",\"mode\":\"NoAnswer\"}",
                    40, 40.012, 40.061,
                    new DateTime(2026, 11, 30, 12, 0, 40, 12),
                    200, true, "HTTP 200 success");

                var restore = new RunEvent(
                    2, null, RunEvent.RestoreSource,
                    "fault clear", "POST /fault {\"action\":\"clear\"}",
                    null, 99.5, 99.6,
                    new DateTime(2026, 11, 30, 12, 1, 39, 500),
                    null, false, "no answer: timeout after 5 s");

                using (var writer = new EventCsvWriter(path))
                {
                    writer.Append(sent);
                    writer.Append(restore);
                }

                Assert.Equal(sent, EventCsv.LoadFor(runCsv)[0]);
                Assert.Equal(restore, EventCsv.LoadFor(runCsv)[1]);

                Assert.Equal(0.012, sent.LatenessS!.Value, 6);
                Assert.Empty(EventCsv.LoadFor(Path.Combine(folder, "other.csv")));
            }
            finally
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
        }

        [Fact]
        public void The_run_csv_header_is_unchanged()
        {
            Assert.Equal(
                "timestamp,time_s,setpoint_kW,output_kW,setpoint_sent_s",
                RunCsv.Header);
        }
    }

    public class StepAnalysisTests
    {
        [Fact]
        public void Standard_deviation_is_taken_over_the_last_quarter_of_the_step()
        {
            var run = new RunData("t", DateTime.Now);

            run.SetpointTime.Add(0);
            run.SetpointValues.Add(1000);

            // 40 s at 1000 kW; the last 10 s alternate 995 / 1005.
            for (int i = 0; i < 160; i++)
            {
                double t = i * 0.25;

                run.OutputTime.Add(t);
                run.OutputValues.Add(t < 30 ? 1000 : (i % 2 == 0 ? 995 : 1005));
            }

            run.EndTime = 40;

            StepResult step = Assert.Single(StepAnalysis.Analyze(run, 50, lastStepRunning: false));

            Assert.Equal(0, step.MeanErrorKw!.Value, 9);
            Assert.Equal(5, step.RmsErrorKw!.Value, 9);

            // Sample standard deviation of 40 values at +-5: 5 * sqrt(40/39).
            Assert.Equal(5 * Math.Sqrt(40.0 / 39), step.StdDevKw!.Value, 9);
        }
    }
}
