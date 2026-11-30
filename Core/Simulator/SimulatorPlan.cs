using System.Globalization;
using System.Text;

namespace HilAutomationSuite
{
    public sealed class SimulatorRestoreOptions
    {
        // A frequency step can trip the simulator's protection (it has
        // a ROCOF element), so the restore ramps back. 0.5 Hz/s is the
        // example rate of the API.
        public double FrequencyRampHzPerSec { get; init; } = 0.5;

        // How long to wait for /status to show the restored values.
        public TimeSpan VerifyTimeout { get; init; } = TimeSpan.FromSeconds(20);

        public int RestoreAttempts { get; init; } = 3;
    }

    // One thing to put back at the end. Action is null when it can not
    // be done automatically (Problem says why).
    public sealed record RestoreItem(
        string Key,
        string Description,
        SimulatorAction? Action,
        string? Problem);

    // What a scenario will do to the simulator and how it will be undone,
    // worked out from the scenario and GET /status before anything is
    // sent. This is what the user confirms.
    public sealed class SimulatorPlan
    {
        private SimulatorPlan(
            Uri simulator,
            IReadOnlyList<ScenarioEvent> events,
            SimulatorStatus baseline,
            IReadOnlyList<RestoreItem> restores,
            IReadOnlyList<string> warnings,
            IReadOnlyList<string> errors)
        {
            Simulator = simulator;
            Events = events;
            Baseline = baseline;
            Restores = restores;
            Warnings = warnings;
            Errors = errors;
        }

        public Uri Simulator { get; }

        public IReadOnlyList<ScenarioEvent> Events { get; }

        // /status as read before the run; the restore target.
        public SimulatorStatus Baseline { get; }

        public IReadOnlyList<RestoreItem> Restores { get; }

        // Shown to the user, do not stop the run.
        public IReadOnlyList<string> Warnings { get; }

        // Stop the run: something could not be restored safely.
        public IReadOnlyList<string> Errors { get; }

        public bool CanRun => Errors.Count == 0;

        public static SimulatorPlan Build(
            Uri simulator,
            IReadOnlyList<ScenarioEvent> events,
            SimulatorStatus baseline,
            SimulatorRestoreOptions options)
        {
            var restores = new List<RestoreItem>();
            var warnings = new List<string>();
            var errors = new List<string>();

            foreach (SimulatorAction action in events.Select(e => e.Action))
            {
                if (restores.Any(r => r.Key == action.RestoreKey))
                    continue;

                restores.Add(RestoreFor(action, baseline, options, errors));
            }

            foreach (RestoreItem item in restores.Where(r => r.Action == null && r.Problem != null))
                warnings.Add(item.Problem!);

            if (restores.Any(r => r.Key == "fault") &&
                baseline.FaultsActive is > 0)
            {
                warnings.Add(
                    $"The simulator already reports {baseline.FaultsActive} active fault(s) " +
                    $"({baseline.DescribeFaults()}). \"fault clear\" removes those too.");
            }

            return new SimulatorPlan(simulator, events, baseline, restores, warnings, errors);
        }

        private static RestoreItem RestoreFor(
            SimulatorAction action,
            SimulatorStatus baseline,
            SimulatorRestoreOptions options,
            List<string> errors)
        {
            string key = action.RestoreKey;

            RestoreItem Missing(string what)
            {
                errors.Add(
                    $"{what} is not in GET /status, so it can not be restored " +
                    $"after \"{action.Describe()}\".");

                return new RestoreItem(key, $"{what}: unknown", null, null);
            }

            RestoreItem To(SimulatorAction restore, string text)
            {
                string? bad = restore.Validate();

                if (bad != null)
                {
                    errors.Add(
                        $"The value read from GET /status for \"{action.Describe()}\" " +
                        $"can not be restored: {bad}");
                }

                return new RestoreItem(key, text, restore, bad);
            }

            switch (action)
            {
                case SetFrequency:
                    return baseline.FrequencyHz is double hz
                        ? To(
                            new SetFrequency(hz, options.FrequencyRampHzPerSec),
                            $"frequency back to {SimulatorAction.Num(hz)} Hz " +
                            $"(ramp {SimulatorAction.Num(options.FrequencyRampHzPerSec)} Hz/s)")
                        : Missing("Frequency");

                case SetVoltage:
                    return baseline.VoltageKv is double kv
                        ? To(new SetVoltage(kv), $"voltage back to {SimulatorAction.Num(kv)} kV")
                        : Missing("Voltage");

                case SetSoc soc:
                    return baseline.BessSoc.TryGetValue(soc.Index, out double percent)
                        ? To(new SetSoc(soc.Index, percent),
                            $"SoC {soc.Index} back to {SimulatorAction.Num(percent)} %")
                        : Missing($"SoC of BESS {soc.Index}");

                case SetIrradiance:
                    return baseline.Irradiance is double irradiance
                        ? To(new SetIrradiance(irradiance),
                            $"irradiance back to {SimulatorAction.Num(irradiance)} %")
                        : Missing("Irradiance");

                case SetCloudVariability:
                    return baseline.CloudVariability is double cloud
                        ? To(new SetCloudVariability(cloud),
                            $"cloud variability back to {SimulatorAction.Num(cloud)}")
                        : Missing("Cloud variability");

                case SetPvNoise:
                    return baseline.PvNoise is bool noise
                        ? To(new SetPvNoise(noise), $"PV noise back to {(noise ? "on" : "off")}")
                        : Missing("PV noise");

                case SetAuxLoad:
                    return baseline.AuxKw is double kw && baseline.AuxKvar is double kvar
                        ? To(new SetAuxLoad(kw, kvar),
                            $"aux load back to {SimulatorAction.Num(kw)} kW, {SimulatorAction.Num(kvar)} kvar")
                        : Missing("Aux load");

                case FaultAction:
                    return To(new FaultClear(), "all injected faults: POST /fault {\"action\":\"clear\"}");

                case SetWorking working:
                    // /status has bess[].running and pv[].running, and
                    // the API does not say which one wmIndex counts.
                    return new RestoreItem(
                        key,
                        $"working {working.Index}: NOT restored",
                        null,
                        $"\"working {working.Index}\" is not restored automatically " +
                        "(the meaning of wmIndex is not documented). " +
                        "Add an explicit event to put it back.");

                default:
                    throw new InvalidOperationException(
                        $"No restore rule for {action.GetType().Name}.");
            }
        }

        // The text of the confirmation dialog and of the runner's output.
        public string ToText()
        {
            var text = new StringBuilder();

            text.AppendLine($"Simulator: {Simulator}");
            text.AppendLine();
            text.AppendLine($"Events to send ({Events.Count}), seconds from the start of the run:");

            foreach (ScenarioEvent e in Events)
            {
                text.AppendLine(
                    $"  @{e.TimeSeconds.ToString("0.###", CultureInfo.InvariantCulture),8} s  " +
                    $"line {e.Line,-3} POST {e.Action.Endpoint} {e.Action.ToJson()}");
            }

            text.AppendLine();
            text.AppendLine("At the end, on Stop, on an error and on closing, it will put back:");

            foreach (RestoreItem item in Restores)
                text.AppendLine($"  - {item.Description}");

            if (Warnings.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("Warnings:");

                foreach (string warning in Warnings)
                    text.AppendLine($"  ! {warning}");
            }

            if (Errors.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("The run can not start:");

                foreach (string error in Errors)
                    text.AppendLine($"  X {error}");
            }

            text.AppendLine();
            text.AppendLine(
                "The simulator is shared: other people see these changes and the " +
                "EMS reacts to them in real time.");

            return text.ToString();
        }
    }
}
