using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HilAutomationSuite
{
    // The whitelist of what a scenario may send to the simulator.
    //
    // Every action is one of the records below, each tied to a fixed
    // endpoint. The base constructor is private protected, so no other
    // assembly can add a type, and SimulatorClient has no way to post an
    // arbitrary path or body. In particular there is no /write-register.
    public abstract record SimulatorAction
    {
        private protected SimulatorAction()
        {
        }

        // Always one of the endpoints of the simulator's HTTP API.
        public abstract string Endpoint { get; }

        // The JSON body, numbers in invariant format.
        public abstract string ToJson();

        // Short form for logs and the confirmation dialog, in the same
        // syntax as the scenario file (without the "@time").
        public abstract string Describe();

        // What the end-of-run restore has to put back. Actions with the
        // same key are restored once, e.g. "soc:1" or "irradiance".
        public abstract string RestoreKey { get; }

        // Null when the values are acceptable. These are sanity limits
        // against typos (a frequency of 495 Hz), not the simulator's own.
        public abstract string? Validate();

        public override string ToString() => Describe();

        // -------------------------------------------------------------
        // Helpers shared by the records
        // -------------------------------------------------------------

        internal static string Obj(params (string Name, object Value)[] fields)
        {
            var map = new Dictionary<string, object>(fields.Length);

            foreach ((string name, object value) in fields)
                map[name] = value;

            return JsonSerializer.Serialize(map);
        }

        internal static string Num(double value) =>
            value.ToString("0.######", CultureInfo.InvariantCulture);

        internal static string? Range(
            string name,
            double value,
            double min,
            double max)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return $"{name} must be a number.";

            if (value < min || value > max)
                return $"{name} must be between {Num(min)} and {Num(max)}.";

            return null;
        }
    }

    public sealed record SetFrequency(double Hz, double? RampHzPerSec = null)
        : SimulatorAction
    {
        public override string Endpoint => "/set-freq";

        // The ramp is optional in the API, so it is only sent when given.
        public override string ToJson() => RampHzPerSec is double ramp
            ? Obj(("frequency", Hz), ("rampHzPerSec", ramp))
            : Obj(("frequency", Hz));

        public override string Describe() =>
            $"freq {Num(Hz)}" +
            (RampHzPerSec is double ramp ? $" ramp {Num(ramp)}" : "");

        public override string RestoreKey => "freq";

        public override string? Validate() =>
            Range("Frequency [Hz]", Hz, 40, 60) ??
            (RampHzPerSec is double ramp
                ? Range("Ramp [Hz/s]", ramp, 0, 10)
                : null);
    }

    public sealed record SetVoltage(double Kv) : SimulatorAction
    {
        public override string Endpoint => "/set-volt";

        public override string ToJson() => Obj(("voltage", Kv));

        public override string Describe() => $"volt {Num(Kv)}";

        public override string RestoreKey => "volt";

        public override string? Validate() => Range("Voltage [kV]", Kv, 1, 40);
    }

    public sealed record SetSoc(int Index, double Percent) : SimulatorAction
    {
        public override string Endpoint => "/set-soc";

        public override string ToJson() =>
            Obj(("socIndex", Index), ("socValue", Percent));

        public override string Describe() => $"soc {Index} {Num(Percent)}";

        public override string RestoreKey => $"soc:{Index}";

        public override string? Validate() =>
            Range("SoC index", Index, 1, 99) ??
            Range("SoC [%]", Percent, 0, 100);
    }

    public sealed record SetWorking(int Index, bool State) : SimulatorAction
    {
        public override string Endpoint => "/set-working";

        public override string ToJson() =>
            Obj(("wmIndex", Index), ("wmState", State));

        public override string Describe() =>
            $"working {Index} {(State ? "on" : "off")}";

        public override string RestoreKey => $"working:{Index}";

        public override string? Validate() =>
            Range("Working index", Index, 1, 99);
    }

    public sealed record SetIrradiance(double Percent) : SimulatorAction
    {
        public override string Endpoint => "/set-pv-irradiance";

        public override string ToJson() => Obj(("irradiance", Percent));

        public override string Describe() => $"irradiance {Num(Percent)}";

        public override string RestoreKey => "irradiance";

        public override string? Validate() =>
            Range("Irradiance [%]", Percent, 0, 100);
    }

    public sealed record SetCloudVariability(double Percent) : SimulatorAction
    {
        public override string Endpoint => "/set-cloud-variability";

        public override string ToJson() => Obj(("variability", Percent));

        public override string Describe() => $"cloud {Num(Percent)}";

        public override string RestoreKey => "cloud";

        public override string? Validate() =>
            Range("Cloud variability", Percent, 0, 100);
    }

    public sealed record SetPvNoise(bool Enabled) : SimulatorAction
    {
        public override string Endpoint => "/set-pv-noise";

        public override string ToJson() => Obj(("enabled", Enabled));

        public override string Describe() => $"noise {(Enabled ? "on" : "off")}";

        public override string RestoreKey => "noise";

        public override string? Validate() => null;
    }

    public sealed record SetAuxLoad(double Kw, double Kvar) : SimulatorAction
    {
        public override string Endpoint => "/set-aux-load";

        public override string ToJson() => Obj(("kw", Kw), ("kvar", Kvar));

        public override string Describe() => $"aux {Num(Kw)} {Num(Kvar)}";

        public override string RestoreKey => "aux";

        public override string? Validate() =>
            Range("Aux kW", Kw, 0, 1000) ??
            Range("Aux kvar", Kvar, -1000, 1000);
    }

    // -----------------------------------------------------------------
    // POST /fault. One record per "action" value; they share the
    // restore key "fault", which is restored with {"action":"clear"}.
    // -----------------------------------------------------------------

    public abstract record FaultAction : SimulatorAction
    {
        private protected FaultAction()
        {
        }

        public override string Endpoint => "/fault";

        public override string RestoreKey => "fault";
    }

    public sealed record FaultServer(
        string Server,
        string Mode,
        int DelayMs) : FaultAction
    {
        public static readonly string[] Modes =
            { "Normal", "NoResponse", "Offline" };

        // "smartlogger" or "port<Port>", e.g. "port504".
        private static readonly Regex ServerName =
            new("^(smartlogger|port[0-9]{1,5})$", RegexOptions.Compiled);

        public static bool IsValidServer(string server) =>
            ServerName.IsMatch(server);

        public override string ToJson() =>
            Obj(
                ("action", "server"),
                ("server", Server),
                ("mode", Mode),
                ("delayMs", DelayMs));

        public override string Describe() =>
            $"fault server {Server} {Mode}" +
            (DelayMs != 0 ? $" {DelayMs}" : "");

        public override string? Validate() =>
            !IsValidServer(Server)
                ? "Server must be \"smartlogger\" or \"port<Port>\", e.g. port504."
                : !Modes.Contains(Mode)
                    ? $"Server mode must be one of: {string.Join(", ", Modes)}."
                    : Range("Delay [ms]", DelayMs, 0, 60000);
    }

    public sealed record FaultMeter(string Meter, string Mode) : FaultAction
    {
        public static readonly string[] Modes =
            { "Normal", "NoAnswer", "GatewayError" };

        // 504u0 POI, 504u1 M1, 504u2 M3, 504u3 LV bus.
        private static readonly Regex MeterKey =
            new("^[0-9]{1,5}u[0-9]{1,2}$", RegexOptions.Compiled);

        public static bool IsValidMeter(string meter) =>
            MeterKey.IsMatch(meter);

        public override string ToJson() =>
            Obj(("action", "meter"), ("meter", Meter), ("mode", Mode));

        public override string Describe() => $"fault meter {Meter} {Mode}";

        public override string? Validate() =>
            !IsValidMeter(Meter)
                ? "Meter key must look like 504u3 (port, 'u', unit)."
                : !Modes.Contains(Mode)
                    ? $"Meter mode must be one of: {string.Join(", ", Modes)}."
                    : null;
    }

    public sealed record FaultForwardDelay(int DelayMs) : FaultAction
    {
        public override string ToJson() =>
            Obj(("action", "forwardDelay"), ("delayMs", DelayMs));

        public override string Describe() => $"fault delay {DelayMs}";

        public override string? Validate() =>
            Range("Delay [ms]", DelayMs, 0, 60000);
    }

    // Both flags are always sent: a missing field is an HTTP 500.
    public sealed record FaultDevice(
        int Unit,
        bool CommLost,
        bool Trip) : FaultAction
    {
        public override string ToJson() =>
            Obj(
                ("action", "device"),
                ("unit", Unit),
                ("commLost", CommLost),
                ("trip", Trip));

        public override string Describe() =>
            $"fault device {Unit} commLost={Bool(CommLost)} trip={Bool(Trip)}";

        public override string? Validate() =>
            Range("Device unit", Unit, 1, 8);

        private static string Bool(bool value) => value ? "true" : "false";
    }

    public sealed record FaultCircuitBreaker(int Cb, bool Open) : FaultAction
    {
        public override string ToJson() =>
            Obj(("action", "cb"), ("cb", Cb), ("open", Open));

        public override string Describe() =>
            $"fault cb {Cb} {(Open ? "open" : "close")}";

        public override string? Validate() => Range("Breaker number", Cb, 1, 2);
    }

    public sealed record FaultClear : FaultAction
    {
        public override string ToJson() => Obj(("action", "clear"));

        public override string Describe() => "fault clear";

        public override string? Validate() => null;
    }
}
