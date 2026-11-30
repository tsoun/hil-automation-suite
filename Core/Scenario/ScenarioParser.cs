using System.Globalization;

namespace HilAutomationSuite
{
    // One action to send to the simulator at Time (seconds on the run
    // clock, the same axis as time_s in the CSV).
    public sealed record ScenarioEvent(
        int Line,
        double TimeSeconds,
        SimulatorAction Action)
    {
        public string Text => $"@{SimulatorAction.Num(TimeSeconds)} {Action.Describe()}";
    }

    // The parsed text of a Custom scenario: the setpoint steps and the
    // simulator events. Either list may be empty, but not both.
    public sealed record ScenarioDefinition(
        IReadOnlyList<SetpointStep> Steps,
        IReadOnlyList<ScenarioEvent> Events)
    {
        public bool HasSteps => Steps.Count > 0;

        public bool HasEvents => Events.Count > 0;

        public double LastEventSeconds =>
            Events.Count == 0 ? 0 : Events.Max(e => e.TimeSeconds);
    }

    // Scenario text, one item per line:
    //
    //     <MW> <seconds>                 setpoint step (as always)
    //     @<time> <action> <arguments>   simulator event
    //
    // Fields are separated by spaces, a tab or ';'. '.' or ',' is the
    // decimal separator, everything after '#' is a comment. Keywords
    // are not case sensitive. See docs/SCENARIOS.md for the actions.
    public static class ScenarioParser
    {
        public static bool TryParse(
            string text,
            out ScenarioDefinition scenario,
            out string error)
        {
            var steps = new List<SetpointStep>();
            var events = new List<ScenarioEvent>();

            scenario = new ScenarioDefinition(steps, events);

            string[] lines = text.Split('\n');

            for (int n = 0; n < lines.Length; n++)
            {
                string line = lines[n];

                int comment = line.IndexOf('#');

                if (comment >= 0)
                    line = line[..comment];

                string[] parts = line.Split(
                    new[] { ' ', '\t', ';', '\r' },
                    StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length == 0)
                    continue;

                int number = n + 1;

                if (parts[0].StartsWith('@'))
                {
                    if (!TryParseEvent(number, parts, out ScenarioEvent? scenarioEvent, out error))
                        return false;

                    events.Add(scenarioEvent!);

                    if (events.Count > MaxEvents)
                    {
                        error = $"At most {MaxEvents} events are allowed.";
                        return false;
                    }

                    continue;
                }

                if (parts.Length != 2 ||
                    !TryParseNumber(parts[0], out double valueMw) ||
                    !TryParseNumber(parts[1], out double seconds))
                {
                    error =
                        $"Line {number}: expected \"MW seconds\" or " +
                        "\"@seconds action ...\".";
                    return false;
                }

                if (seconds <= 0)
                {
                    error = $"Line {number}: hold time must be above 0 s.";
                    return false;
                }

                steps.Add(new SetpointStep(
                    valueMw,
                    TimeSpan.FromSeconds(seconds)));

                if (steps.Count > ScenarioSetpointSource.MaxSteps)
                {
                    error = $"At most {ScenarioSetpointSource.MaxSteps} steps are allowed.";
                    return false;
                }
            }

            if (steps.Count == 0 && events.Count == 0)
            {
                error = "Enter at least one step or event.";
                return false;
            }

            // Stable, so events at the same time keep the file order.
            events.Sort((a, b) =>
            {
                int byTime = a.TimeSeconds.CompareTo(b.TimeSeconds);

                return byTime != 0 ? byTime : a.Line.CompareTo(b.Line);
            });

            error = "";
            return true;
        }

        public const int MaxEvents = 1000;

        // The text of an event with its line number, e.g.
        // "Line 7: unknown action "x"."
        private static bool TryParseEvent(
            int line,
            string[] parts,
            out ScenarioEvent? scenarioEvent,
            out string error)
        {
            scenarioEvent = null;

            if (!TryParseTime(parts[0][1..], out double time, out string? timeError))
            {
                error = $"Line {line}: {timeError}";
                return false;
            }

            if (parts.Length < 2)
            {
                error =
                    $"Line {line}: event at {parts[0]} has no action. " +
                    $"Actions: {ActionList}.";
                return false;
            }

            // Arguments after the action word, in a form the helpers
            // below can consume one by one.
            var args = new Args(parts, 2);

            string verb = parts[1].ToLowerInvariant();

            SimulatorAction? action;
            string? problem;

            switch (verb)
            {
                case "freq":
                case "frequency":
                    problem = ParseFrequency(args, out action);
                    break;

                case "volt":
                case "voltage":
                    double kv = 0;
                    problem = args.Number("voltage [kV]", out kv) ??
                              args.End();
                    action = problem == null ? new SetVoltage(kv) : null;
                    break;

                case "soc":
                {
                    int index = 0;
                    double percent = 0;
                    problem = args.Integer("SoC index", out index) ??
                              args.Number("SoC [%]", out percent) ??
                              args.End();
                    action = problem == null ? new SetSoc(index, percent) : null;
                    break;
                }

                case "working":
                {
                    int index = 0;
                    bool state = false;
                    problem = args.Integer("index", out index) ??
                              args.Bool("on/off", out state) ??
                              args.End();
                    action = problem == null ? new SetWorking(index, state) : null;
                    break;
                }

                case "irradiance":
                    double irradiance = 0;
                    problem = args.Number("irradiance [%]", out irradiance) ??
                              args.End();
                    action = problem == null ? new SetIrradiance(irradiance) : null;
                    break;

                case "cloud":
                case "cloudvariability":
                    double variability = 0;
                    problem = args.Number("variability [0-100]", out variability) ??
                              args.End();
                    action = problem == null ? new SetCloudVariability(variability) : null;
                    break;

                case "noise":
                    bool noise = false;
                    problem = args.Bool("on/off", out noise) ?? args.End();
                    action = problem == null ? new SetPvNoise(noise) : null;
                    break;

                case "aux":
                {
                    double kw = 0;
                    double kvar = 0;
                    problem = args.Number("kW", out kw) ??
                              args.Number("kvar", out kvar) ??
                              args.End();
                    action = problem == null ? new SetAuxLoad(kw, kvar) : null;
                    break;
                }

                case "fault":
                    problem = ParseFault(args, out action);
                    break;

                default:
                    problem = $"unknown action \"{parts[1]}\". Actions: {ActionList}.";
                    action = null;
                    break;
            }

            if (problem == null)
                problem = action!.Validate();

            if (problem != null)
            {
                error = $"Line {line}: {problem}";
                return false;
            }

            scenarioEvent = new ScenarioEvent(line, time, action!);
            error = "";
            return true;
        }

        private const string ActionList =
            "freq, volt, soc, working, irradiance, cloud, noise, aux, fault";

        private static string? ParseFrequency(
            Args args,
            out SimulatorAction? action)
        {
            action = null;

            double hz = 0;

            string? problem = args.Number("frequency [Hz]", out hz);

            if (problem != null)
                return problem;

            double? ramp = null;

            if (args.HasMore)
            {
                double rampValue = 0;

                problem = args.Keyword("ramp") ??
                          args.Number("ramp [Hz/s]", out rampValue);

                if (problem != null)
                    return problem;

                ramp = rampValue;
            }

            problem = args.End();

            if (problem != null)
                return problem;

            action = new SetFrequency(hz, ramp);
            return null;
        }

        private const string FaultList =
            "server, meter, delay, device, cb, clear";

        private static string? ParseFault(
            Args args,
            out SimulatorAction? action)
        {
            action = null;

            if (!args.HasMore)
                return $"fault needs a kind: {FaultList}.";

            string kind = args.Next().ToLowerInvariant();

            string? problem;

            switch (kind)
            {
                case "clear":
                    problem = args.End();
                    action = problem == null ? new FaultClear() : null;
                    return problem;

                case "server":
                {
                    string server = "";
                    string mode = "";

                    problem = args.Word("server (smartlogger or port504)", out server) ??
                              args.Word("mode", out mode);

                    if (problem != null)
                        return problem;

                    int delay = 0;

                    if (args.HasMore)
                    {
                        problem = args.Integer("delay [ms]", out delay);

                        if (problem != null)
                            return problem;
                    }

                    problem = args.End();

                    if (problem != null)
                        return problem;

                    action = new FaultServer(
                        server.ToLowerInvariant(),
                        Canonical(mode, FaultServer.Modes),
                        delay);

                    return null;
                }

                case "meter":
                {
                    string meter = "";
                    string mode = "";

                    problem = args.Word("meter key (e.g. 504u3)", out meter) ??
                              args.Word("mode", out mode) ??
                              args.End();

                    action = problem == null
                        ? new FaultMeter(
                            meter.ToLowerInvariant(),
                            Canonical(mode, FaultMeter.Modes))
                        : null;

                    return problem;
                }

                case "delay":
                case "forwarddelay":
                {
                    int delay = 0;

                    problem = args.Integer("delay [ms]", out delay) ??
                              args.End();

                    action = problem == null ? new FaultForwardDelay(delay) : null;
                    return problem;
                }

                case "device":
                {
                    int unit = 0;

                    problem = args.Integer("unit (1-8)", out unit);

                    if (problem != null)
                        return problem;

                    bool? commLost = null;
                    bool? trip = null;

                    // commLost=<bool> and trip=<bool>, in any order.
                    // Both are required: a missing field is a 500.
                    while (args.HasMore)
                    {
                        string option = args.Next();

                        int equals = option.IndexOf('=');

                        if (equals < 0 ||
                            !Args.TryParseBool(option[(equals + 1)..], out bool value))
                        {
                            return $"expected commLost=true/false or trip=true/false, got \"{option}\".";
                        }

                        switch (option[..equals].ToLowerInvariant())
                        {
                            case "commlost":
                                commLost = value;
                                break;

                            case "trip":
                                trip = value;
                                break;

                            default:
                                return $"unknown device option \"{option[..equals]}\". Use commLost=... and trip=...";
                        }
                    }

                    if (commLost == null || trip == null)
                        return "fault device needs both commLost=true/false and trip=true/false.";

                    action = new FaultDevice(unit, commLost.Value, trip.Value);
                    return null;
                }

                case "cb":
                {
                    int cb = 0;
                    string state = "";

                    problem = args.Integer("breaker number", out cb) ??
                              args.Word("open or close", out state) ??
                              args.End();

                    if (problem != null)
                        return problem;

                    switch (state.ToLowerInvariant())
                    {
                        case "open":
                            action = new FaultCircuitBreaker(cb, true);
                            return null;

                        case "close":
                        case "closed":
                            action = new FaultCircuitBreaker(cb, false);
                            return null;

                        default:
                            return $"expected open or close, got \"{state}\".";
                    }
                }

                default:
                    return $"unknown fault kind \"{kind}\". Kinds: {FaultList}.";
            }
        }

        // "noanswer" -> "NoAnswer"; unknown text is kept so Validate()
        // can report it with the list of valid modes.
        private static string Canonical(string value, string[] known) =>
            known.FirstOrDefault(k =>
                string.Equals(k, value, StringComparison.OrdinalIgnoreCase))
            ?? value;

        // 20, 20.5, 20s, 1:30 or 1:02:03 (hours:minutes:seconds).
        public static bool TryParseTime(
            string text,
            out double seconds,
            out string? error)
        {
            seconds = 0;
            error = null;

            string value = text.EndsWith('s') || text.EndsWith('S')
                ? text[..^1]
                : text;

            string[] fields = value.Split(':');

            double total = 0;
            bool valid = fields.Length is >= 1 and <= 3 && value.Length > 0;

            for (int i = 0; valid && i < fields.Length; i++)
            {
                // Only the last field (seconds) may have decimals.
                bool last = i == fields.Length - 1;

                if (!TryParseNumber(fields[i], out double field) ||
                    field < 0 ||
                    (!last && field != Math.Floor(field)))
                {
                    valid = false;
                    break;
                }

                total = total * 60 + field;
            }

            if (!valid || double.IsNaN(total) || double.IsInfinity(total))
            {
                error =
                    $"\"@{text}\" is not a time. Use seconds from the start " +
                    "of the run, e.g. @20, @12.5 or @1:30.";
                return false;
            }

            if (total > MaxEventSeconds)
            {
                error = $"\"@{text}\" is later than {MaxEventSeconds / 3600:0} hours.";
                return false;
            }

            seconds = total;
            return true;
        }

        private const double MaxEventSeconds = 24 * 3600;

        internal static bool TryParseNumber(
            string text,
            out double value) =>
            double.TryParse(
                text.Replace(',', '.'),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value) &&
            !double.IsNaN(value) &&
            !double.IsInfinity(value);

        // The arguments of one event line, consumed left to right. Each
        // method returns null on success or the problem as text.
        private sealed class Args
        {
            private readonly string[] _parts;
            private int _next;

            public Args(string[] parts, int first)
            {
                _parts = parts;
                _next = first;
            }

            public bool HasMore => _next < _parts.Length;

            public string Next() => _parts[_next++];

            public string? Word(string what, out string value)
            {
                value = "";

                if (!HasMore)
                    return $"missing {what}.";

                value = Next();
                return null;
            }

            public string? Number(string what, out double value)
            {
                value = 0;

                if (!HasMore)
                    return $"missing {what}.";

                string text = Next();

                return TryParseNumber(text, out value)
                    ? null
                    : $"{what}: \"{text}\" is not a number.";
            }

            public string? Integer(string what, out int value)
            {
                value = 0;

                if (!HasMore)
                    return $"missing {what}.";

                string text = Next();

                return int.TryParse(
                        text,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out value)
                    ? null
                    : $"{what}: \"{text}\" is not a whole number.";
            }

            public string? Bool(string what, out bool value)
            {
                value = false;

                if (!HasMore)
                    return $"missing {what}.";

                string text = Next();

                return TryParseBool(text, out value)
                    ? null
                    : $"\"{text}\" is not {what}.";
            }

            public string? Keyword(string keyword)
            {
                string text = HasMore ? Next() : "";

                return string.Equals(text, keyword, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : $"expected \"{keyword}\", got \"{text}\".";
            }

            // Nothing may follow, so a typo is not silently ignored.
            public string? End() =>
                HasMore
                    ? $"unexpected \"{_parts[_next]}\"."
                    : null;

            public static bool TryParseBool(string text, out bool value)
            {
                switch (text.ToLowerInvariant())
                {
                    case "on":
                    case "true":
                    case "yes":
                    case "1":
                        value = true;
                        return true;

                    case "off":
                    case "false":
                    case "no":
                    case "0":
                        value = false;
                        return true;

                    default:
                        value = false;
                        return false;
                }
            }
        }
    }
}
