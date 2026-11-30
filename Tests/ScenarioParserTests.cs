using Xunit;

namespace HilAutomationSuite.Tests
{
    public class ScenarioParserTests
    {
        private static ScenarioDefinition Parse(string text)
        {
            Assert.True(
                ScenarioParser.TryParse(text, out ScenarioDefinition scenario, out string error),
                error);

            return scenario;
        }

        private static string Fail(string text)
        {
            Assert.False(ScenarioParser.TryParse(text, out _, out string error));

            return error;
        }

        private static string Json(string eventText) =>
            Parse(eventText).Events.Single().Action.ToJson();

        // ---- the scenarios that existed before still work -------------

        [Fact]
        public void Old_custom_scenario_gives_the_same_steps()
        {
            ScenarioDefinition scenario = Parse(
                "# MW   seconds\n" +
                "0      60\n" +
                "1,25   120   # comma decimal, comment\r\n" +
                "\n" +
                "2.5;60\n" +
                "-0.5\t90\n");

            Assert.Empty(scenario.Events);

            Assert.Equal(
                new[]
                {
                    new SetpointStep(0, TimeSpan.FromSeconds(60)),
                    new SetpointStep(1.25, TimeSpan.FromSeconds(120)),
                    new SetpointStep(2.5, TimeSpan.FromSeconds(60)),
                    new SetpointStep(-0.5, TimeSpan.FromSeconds(90)),
                },
                scenario.Steps);
        }

        [Fact]
        public void Old_errors_keep_the_line_number()
        {
            Assert.StartsWith("Line 2: hold time must be above 0 s.", Fail("1 10\n2 0\n"));
            Assert.StartsWith("Line 3: expected", Fail("1 10\n2 10\nabc 10\n"));
            Assert.StartsWith("Line 1: expected", Fail("1 2 3\n"));
        }

        [Fact]
        public void Empty_text_is_an_error()
        {
            Assert.Equal("Enter at least one step or event.", Fail("# nothing\n\n"));
        }

        // ---- events ---------------------------------------------------

        [Fact]
        public void The_example_of_the_task_parses()
        {
            ScenarioDefinition scenario = Parse(
                "# MW   seconds\n" +
                "1.5    60\n" +
                "@20  irradiance 40\n" +
                "@40  fault meter 504u3 NoAnswer\n" +
                "@50  fault clear\n" +
                "@55  soc 1 80\n");

            Assert.Single(scenario.Steps);

            Assert.Equal(
                new[] { 20.0, 40, 50, 55 },
                scenario.Events.Select(e => e.TimeSeconds));

            Assert.Equal(
                new[] { 3, 4, 5, 6 },
                scenario.Events.Select(e => e.Line));

            Assert.Equal("""{"irradiance":40}""", scenario.Events[0].Action.ToJson());
            Assert.Equal("""{"action":"meter","meter":"504u3","mode":"NoAnswer"}""", scenario.Events[1].Action.ToJson());
            Assert.Equal("""{"action":"clear"}""", scenario.Events[2].Action.ToJson());
            Assert.Equal("""{"socIndex":1,"socValue":80}""", scenario.Events[3].Action.ToJson());
        }

        [Fact]
        public void Every_action_builds_the_documented_body()
        {
            Assert.Equal("""{"frequency":49.5}""", Json("@1 freq 49.5"));
            Assert.Equal("""{"frequency":49.5,"rampHzPerSec":0.5}""", Json("@1 freq 49.5 ramp 0.5"));
            Assert.Equal("""{"voltage":20.5}""", Json("@1 volt 20.5"));
            Assert.Equal("""{"socIndex":1,"socValue":80}""", Json("@1 soc 1 80"));
            Assert.Equal("""{"wmIndex":1,"wmState":true}""", Json("@1 working 1 on"));
            Assert.Equal("""{"wmIndex":2,"wmState":false}""", Json("@1 working 2 false"));
            Assert.Equal("""{"irradiance":75}""", Json("@1 irradiance 75"));
            Assert.Equal("""{"variability":30}""", Json("@1 cloud 30"));
            Assert.Equal("""{"enabled":true}""", Json("@1 noise on"));
            Assert.Equal("""{"kw":50,"kvar":-10}""", Json("@1 aux 50 -10"));

            Assert.Equal(
                """{"action":"server","server":"smartlogger","mode":"NoResponse","delayMs":500}""",
                Json("@1 fault server smartlogger NoResponse 500"));

            Assert.Equal(
                """{"action":"server","server":"port504","mode":"Offline","delayMs":0}""",
                Json("@1 fault server port504 offline"));

            Assert.Equal(
                """{"action":"forwardDelay","delayMs":2000}""",
                Json("@1 fault delay 2000"));

            Assert.Equal(
                """{"action":"device","unit":1,"commLost":true,"trip":true}""",
                Json("@1 fault device 1 commLost=true trip=true"));

            Assert.Equal(
                """{"action":"device","unit":8,"commLost":false,"trip":true}""",
                Json("@1 fault device 8 trip=yes commlost=no"));

            Assert.Equal(
                """{"action":"cb","cb":1,"open":true}""",
                Json("@1 fault cb 1 open"));

            Assert.Equal(
                """{"action":"cb","cb":1,"open":false}""",
                Json("@1 fault cb 1 close"));
        }

        [Theory]
        [InlineData("@20", 20)]
        [InlineData("@12.5", 12.5)]
        [InlineData("@12,5", 12.5)]
        [InlineData("@20s", 20)]
        [InlineData("@1:30", 90)]
        [InlineData("@1:02:03", 3723)]
        [InlineData("@0", 0)]
        public void Time_formats(string time, double seconds)
        {
            Assert.Equal(seconds, Parse($"{time} fault clear").Events.Single().TimeSeconds);
        }

        [Fact]
        public void Keywords_are_not_case_sensitive_and_unsorted_events_are_ordered()
        {
            ScenarioDefinition scenario = Parse(
                "@30 FAULT CLEAR\n" +
                "@10 Irradiance 40\n" +
                "@10 soc 1 50\n");

            Assert.Equal(
                new[] { "irradiance 40", "soc 1 50", "fault clear" },
                scenario.Events.Select(e => e.Action.Describe()));
        }

        [Fact]
        public void An_event_only_scenario_is_valid()
        {
            ScenarioDefinition scenario = Parse("@10 fault meter 504u3 NoAnswer\n@20 fault clear\n");

            Assert.False(scenario.HasSteps);
            Assert.Equal(2, scenario.Events.Count);
            Assert.Equal(20, scenario.LastEventSeconds);
        }

        [Theory]
        [InlineData("1 10\n@5 irradience 40", "Line 2: unknown action \"irradience\"")]
        [InlineData("@abc fault clear", "Line 1: \"@abc\" is not a time")]
        [InlineData("@-5 fault clear", "Line 1: \"@-5\" is not a time")]
        [InlineData("@5", "Line 1: event at @5 has no action")]
        [InlineData("\n\n@5 soc 1", "Line 3: missing SoC [%]")]
        [InlineData("@5 soc x 80", "Line 1: SoC index: \"x\" is not a whole number")]
        [InlineData("@5 irradiance 140", "Line 1: Irradiance [%] must be between 0 and 100")]
        [InlineData("@5 irradiance 40 50", "Line 1: unexpected \"50\"")]
        [InlineData("@5 fault", "Line 1: fault needs a kind")]
        [InlineData("@5 fault meter 504u3 Broken", "Line 1: Meter mode must be one of: Normal, NoAnswer, GatewayError")]
        [InlineData("@5 fault meter x NoAnswer", "Line 1: Meter key must look like 504u3")]
        [InlineData("@5 fault device 1 trip=true", "Line 1: fault device needs both commLost")]
        [InlineData("@5 fault device 9 commLost=true trip=true", "Line 1: Device unit must be between 1 and 8")]
        [InlineData("@5 fault cb 1 ajar", "Line 1: expected open or close")]
        [InlineData("@5 aux 5000 0", "Line 1: Aux kW must be between 0 and 1000")]
        [InlineData("@5 freq 495", "Line 1: Frequency [Hz] must be between 40 and 60")]
        [InlineData("@5 freq 49 rampp 1", "Line 1: expected \"ramp\", got \"rampp\"")]
        [InlineData("@5 noise maybe", "Line 1: \"maybe\" is not on/off")]
        public void Errors_have_the_line_number_and_a_clear_message(string text, string expectedStart)
        {
            Assert.StartsWith(expectedStart, Fail(text));
        }

        // ---- whitelist ------------------------------------------------

        [Theory]
        [InlineData("@5 write-register 10126 5")]
        [InlineData("@5 write_register 1 2")]
        [InlineData("@5 POST /write-register")]
        [InlineData("@5 fault write-register")]
        public void write_register_is_not_an_action(string text)
        {
            Assert.StartsWith("Line 1: unknown", Fail(text));
        }

        [Fact]
        public void Only_the_documented_endpoints_exist()
        {
            string[] allowed =
            {
                "/set-freq", "/set-volt", "/set-soc", "/set-working",
                "/set-pv-irradiance", "/set-cloud-variability", "/set-pv-noise",
                "/set-aux-load", "/fault",
            };

            var types = typeof(SimulatorAction).Assembly.GetTypes()
                .Where(t => typeof(SimulatorAction).IsAssignableFrom(t) && !t.IsAbstract)
                .ToList();

            Assert.NotEmpty(types);

            foreach (SimulatorAction action in new SimulatorAction[]
            {
                new SetFrequency(50), new SetVoltage(20), new SetSoc(1, 50),
                new SetWorking(1, true), new SetIrradiance(50), new SetCloudVariability(5),
                new SetPvNoise(true), new SetAuxLoad(1, 1),
                new FaultServer("smartlogger", "Normal", 0), new FaultMeter("504u0", "Normal"),
                new FaultForwardDelay(0), new FaultDevice(1, false, false),
                new FaultCircuitBreaker(1, false), new FaultClear(),
            })
            {
                Assert.Contains(action.Endpoint, allowed);
            }

            // No type outside the list above was added without this
            // test being updated.
            Assert.Equal(14, types.Count);
        }
    }
}
