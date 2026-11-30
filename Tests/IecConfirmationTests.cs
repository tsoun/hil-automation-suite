using System.Text.Json;
using HilAutomationSuite.Runner;
using Xunit;

namespace HilAutomationSuite.Tests
{
    // The answer of the IEC-104 peer to a setpoint: ACT_CON, a refusal, or
    // nothing. Against the fake EMS on localhost.
    [Collection("runner")]
    public class IecConfirmationTests : IDisposable
    {
        private readonly FakePlant _plant = new() { NoiseKw = 0.2 };
        private readonly FakeModbus _modbus;
        private readonly FakeIec _iec;
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "hil_" + Guid.NewGuid().ToString("N"));

        public IecConfirmationTests()
        {
            _modbus = new FakeModbus(_plant);
            _iec = new FakeIec(_plant);

            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "settings.json"), "{}");
        }

        public void Dispose()
        {
            _modbus.Dispose();
            _iec.Dispose();

            try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
        }

        private Iec104Client Client(SimulationData data) =>
            new(
                "127.0.0.1",
                _iec.Port,
                1,
                50943,
                data,
                new ScenarioSetpointSource(
                    new[] { new SetpointStep(0.5, TimeSpan.FromSeconds(30)) },
                    repeat: false));

        private static async Task WaitFor(Func<bool> condition, double seconds)
        {
            var timeout = DateTime.UtcNow.AddSeconds(seconds);

            while (!condition())
            {
                Assert.True(DateTime.UtcNow < timeout, "timed out");

                await Task.Delay(20);
            }
        }

        [Fact]
        public async Task A_confirmed_setpoint_is_counted_as_confirmed()
        {
            var client = Client(new SimulationData());

            client.Start();

            try
            {
                await WaitFor(() => client.SetpointsConfirmed == 1, 5);

                Assert.Equal(SetpointConfirmation.Confirmed, client.LastConfirmation);
                Assert.Equal(0, client.SetpointsRejected);
                Assert.Equal(0, client.SetpointsUnconfirmed);
            }
            finally
            {
                client.Stop();
            }
        }

        [Theory]
        [InlineData(IecAnswer.Reject)]
        [InlineData(IecAnswer.UnknownIoa)]
        public async Task A_refused_setpoint_is_counted_as_rejected(IecAnswer answer)
        {
            _iec.Answer = answer;

            var client = Client(new SimulationData());

            client.Start();

            try
            {
                await WaitFor(() => client.SetpointsRejected == 1, 5);

                Assert.Equal(SetpointConfirmation.Rejected, client.LastConfirmation);
                Assert.Equal(0, client.SetpointsConfirmed);
                Assert.Empty(_plant.SetpointsReceived);
            }
            finally
            {
                client.Stop();
            }
        }

        [Fact]
        public async Task A_setpoint_without_answer_is_counted_after_the_timeout()
        {
            _iec.Answer = IecAnswer.Silent;

            var client = Client(new SimulationData());

            client.Start();

            try
            {
                await WaitFor(() => client.LastConfirmation == SetpointConfirmation.Pending, 5);

                // Not before the timeout.
                await Task.Delay(Iec104Client.ConfirmationTimeout - TimeSpan.FromMilliseconds(500));

                Assert.Equal(0, client.SetpointsUnconfirmed);

                await WaitFor(() => client.SetpointsUnconfirmed == 1, 3);

                Assert.Equal(SetpointConfirmation.NoAnswer, client.LastConfirmation);
            }
            finally
            {
                client.Stop();
            }
        }

        // ---- the runner ----------------------------------------------

        private async Task<(int Exit, JsonElement Result)> RunRunner()
        {
            string scenario = Path.Combine(_folder, "scenario.txt");

            File.WriteAllText(scenario, "0.5 3\n0 3\n");

            string[] args =
            {
                scenario,
                "--settings", Path.Combine(_folder, "settings.json"),
                "--output", Path.Combine(_folder, "out"),
                "--name", "run",
                "--iec-ip", "127.0.0.1", "--iec-port", _iec.Port.ToString(),
                "--modbus-ip", "127.0.0.1", "--modbus-port", _modbus.Port.ToString(),
                "--tail", "1",
            };

            TextWriter original = Console.Out;

            Console.SetOut(new StringWriter());

            int exit;

            try
            {
                exit = await Program.Main(args);
            }
            finally
            {
                Console.SetOut(original);
            }

            using JsonDocument document = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(_folder, "out", "run_result.json")));

            return (exit, document.RootElement.Clone());
        }

        [Fact]
        public async Task The_runner_reports_the_confirmations()
        {
            var (exit, result) = await RunRunner();

            Assert.Equal(ExitCode.Pass, exit);

            JsonElement iec = result.GetProperty("iec");

            Assert.Equal(2, iec.GetProperty("sent").GetInt32());
            Assert.Equal(2, iec.GetProperty("confirmed").GetInt32());
            Assert.Empty(result.GetProperty("warnings").EnumerateArray());
        }

        [Fact]
        public async Task A_rejected_setpoint_fails_the_run()
        {
            _iec.Answer = IecAnswer.Reject;

            var (exit, result) = await RunRunner();

            Assert.Equal(ExitCode.RunFailed, exit);
            Assert.Equal(2, result.GetProperty("iec").GetProperty("rejected").GetInt32());
            Assert.Contains(
                result.GetProperty("errors").EnumerateArray(),
                e => e.GetString()!.Contains("rejected by the IEC-104 peer"));
        }

        [Fact]
        public async Task Setpoints_without_confirmation_are_a_warning_only()
        {
            // A peer that never confirms may still apply the setpoints.
            _iec.Answer = IecAnswer.Silent;

            var (exit, result) = await RunRunner();

            Assert.Equal(ExitCode.Pass, exit);
            Assert.Equal(2, result.GetProperty("iec").GetProperty("unconfirmed").GetInt32());
            Assert.Contains(
                result.GetProperty("warnings").EnumerateArray(),
                w => w.GetString()!.Contains("no confirmation (ACT_CON)"));
        }
    }
}
