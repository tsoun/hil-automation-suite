using System.Text.Json;
using System.Text.Json.Serialization;

namespace HilAutomationSuite.Runner
{
    // The JSON file written at the end of a run. Times are seconds on the
    // run clock, the same axis as time_s in the CSV.
    public sealed class RunResult
    {
        public string Tool { get; set; } = "HilAutomationSuite.Runner";

        // PASS, FAIL (a criterion failed) or ERROR (the run did not go as
        // scripted). See exitCode.
        public string Verdict { get; set; } = "ERROR";

        public int ExitCode { get; set; } = Runner.ExitCode.RunFailed;

        public DateTime StartedAt { get; set; }
        public DateTime FinishedAt { get; set; }
        public double DurationS { get; set; }
        public int Samples { get; set; }

        public ScenarioInfo Scenario { get; set; } = new();
        public NetworkInfo Network { get; set; } = new();
        public FilesInfo Files { get; set; } = new();

        // Why the run ended early, one entry per problem. Empty on a
        // normal run.
        public List<string> Errors { get; set; } = new();

        // Worth a look, but not a failure (e.g. setpoints without
        // confirmation from the IEC-104 peer).
        public List<string> Warnings { get; set; } = new();

        public IecInfo? Iec { get; set; }

        public List<SetpointInfo> Setpoints { get; set; } = new();
        public List<StepInfo> Steps { get; set; } = new();
        public List<EventInfo> Events { get; set; } = new();

        public CriteriaInfo? Criteria { get; set; }
        public SimulatorInfo? Simulator { get; set; }

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        public void Write(string path) =>
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    public sealed class ScenarioInfo
    {
        public string File { get; set; } = "";
        public int SetpointSteps { get; set; }
        public int SimulatorEvents { get; set; }
        public double SetpointSeconds { get; set; }
        public double ToleranceKw { get; set; }
        public double TailSeconds { get; set; }
    }

    public sealed class NetworkInfo
    {
        public string? Iec { get; set; }
        public string Modbus { get; set; } = "";
        public string? Simulator { get; set; }
    }

    // Answers of the IEC-104 peer to the setpoints (ACT_CON).
    public sealed class IecInfo
    {
        public int Sent { get; set; }
        public int Confirmed { get; set; }
        public int Rejected { get; set; }
        public int Unconfirmed { get; set; }
    }

    public sealed class FilesInfo
    {
        public string Csv { get; set; } = "";
        public string? Events { get; set; }
        public string Result { get; set; } = "";
    }

    public sealed class SetpointInfo
    {
        public double SentS { get; set; }
        public double Kw { get; set; }
    }

    public sealed class StepInfo
    {
        public int Number { get; set; }
        public double TimeS { get; set; }
        public double DurationS { get; set; }
        public double? FromKw { get; set; }
        public double ToKw { get; set; }
        public int Samples { get; set; }
        public bool Applicable { get; set; }
        public double? T10S { get; set; }
        public double? T90S { get; set; }
        public double? SettlingS { get; set; }
        public double? OvershootKw { get; set; }
        public double? OvershootPct { get; set; }

        // Over the last 25 % of the step.
        public double? MeanErrorKw { get; set; }
        public double? StdDevKw { get; set; }
        public double? RmsErrorKw { get; set; }
        public int SteadySamples { get; set; }

        // Simulator events that went out during this step, by their real
        // time.
        public List<StepEventInfo> Events { get; set; } = new();
    }

    public sealed class StepEventInfo
    {
        public int Event { get; set; }
        public string Action { get; set; } = "";
        public double SentS { get; set; }
        public double OffsetInStepS { get; set; }
    }

    public sealed class EventInfo
    {
        public int Number { get; set; }
        public string Source { get; set; } = "";
        public int? Line { get; set; }
        public string Action { get; set; } = "";
        public double? ScheduledS { get; set; }
        public double SentS { get; set; }
        public double CompletedS { get; set; }
        public double? LatenessS { get; set; }
        public DateTime SentTimestamp { get; set; }
        public int? HttpStatus { get; set; }
        public bool Ok { get; set; }
        public string Result { get; set; } = "";
    }

    public sealed class CriteriaInfo
    {
        public string Name { get; set; } = "";
        public string File { get; set; } = "";
        public bool Passed { get; set; }
        public int StepsEvaluated { get; set; }
        public List<string> Problems { get; set; } = new();
        public List<RuleCheck> Checks { get; set; } = new();
        public int Failed { get; set; }
    }

    public sealed class SimulatorInfo
    {
        public string Url { get; set; } = "";
        public double? BaselineFrequencyHz { get; set; }
        public double? BaselineVoltageKv { get; set; }
        public double? BaselineIrradiance { get; set; }
        public double? BaselineAuxKw { get; set; }
        public int? BaselineFaultsActive { get; set; }
        public List<string> Warnings { get; set; } = new();
        public bool RestoreNeeded { get; set; }
        public bool RestoreOk { get; set; }
        public bool RestoreVerified { get; set; }
        public List<string> RestoreActions { get; set; } = new();
        public List<string> RestoreProblems { get; set; } = new();
        public int EventsSent { get; set; }
        public int EventsFailed { get; set; }
    }
}
