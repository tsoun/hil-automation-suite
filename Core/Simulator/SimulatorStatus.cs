using System.Globalization;
using System.Text.Json;

namespace HilAutomationSuite
{
    // The parts of GET /status the scenario engine needs: the values
    // that are read at the start and put back at the end, and the fault
    // state, so a test can check that an injected fault is visible.
    // Anything that is missing in the JSON stays null.
    public sealed class SimulatorStatus
    {
        private readonly Dictionary<int, double> _bessSoc = new();
        private readonly Dictionary<string, string> _meterModes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _deviceFaults = new();

        private SimulatorStatus(string raw)
        {
            Raw = raw;
        }

        public string Raw { get; }

        // kpi
        public double? FrequencyHz { get; private set; }
        public double? VoltageKv { get; private set; }
        public double? AuxKw { get; private set; }
        public double? AuxKvar { get; private set; }

        // Top level
        public double? Irradiance { get; private set; }
        public double? CloudVariability { get; private set; }
        public bool? PvNoise { get; private set; }

        // bess[].soc by bess[].index (1-based, like socIndex)
        public IReadOnlyDictionary<int, double> BessSoc => _bessSoc;

        // faults
        public int? FaultsActive { get; private set; }
        public string? SmartLoggerMode { get; private set; }
        public int? ForwardDelayMs { get; private set; }
        public bool? Cb1Open { get; private set; }
        public bool? Cb2Open { get; private set; }

        public IReadOnlyDictionary<string, string> MeterModes => _meterModes;

        // Devices with commLost or tripped set, e.g. "unit 1 (PV 1): tripped".
        public IReadOnlyList<string> DeviceFaults => _deviceFaults;

        // "Normal" for a meter without a fault, null if the key is not
        // in the status.
        public string? MeterMode(string key) =>
            _meterModes.TryGetValue(key, out string? mode) ? mode : null;

        // One line for the log and the test output.
        public string DescribeFaults()
        {
            var parts = new List<string>
            {
                $"faults.active={FaultsActive?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
            };

            foreach (var (key, mode) in _meterModes)
            {
                if (!string.Equals(mode, "Normal", StringComparison.OrdinalIgnoreCase))
                    parts.Add($"meter {key}={mode}");
            }

            if (SmartLoggerMode != null &&
                !string.Equals(SmartLoggerMode, "Normal", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"smartlogger={SmartLoggerMode}");
            }

            if (ForwardDelayMs is > 0)
                parts.Add($"forwardDelay={ForwardDelayMs} ms");

            if (Cb1Open == true)
                parts.Add("cb1 open");

            if (Cb2Open == true)
                parts.Add("cb2 open");

            parts.AddRange(_deviceFaults);

            return string.Join(", ", parts);
        }

        // Throws JsonException when the text is not a JSON object.
        public static SimulatorStatus Parse(string json)
        {
            using JsonDocument document = JsonDocument.Parse(json);

            JsonElement root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("The status is not a JSON object.");

            var status = new SimulatorStatus(json);

            if (Child(root, "kpi") is JsonElement kpi)
            {
                status.FrequencyHz = Number(kpi, "frequencyHz");
                status.VoltageKv = Number(kpi, "voltageKv");
                status.AuxKw = Number(kpi, "auxKw");
                status.AuxKvar = Number(kpi, "auxKvar");
            }

            status.Irradiance = Number(root, "irradiance");
            status.CloudVariability = Number(root, "cloudVariability");

            if (Child(root, "pvNoise") is JsonElement noise &&
                noise.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                status.PvNoise = noise.GetBoolean();
            }

            if (Child(root, "bess") is { ValueKind: JsonValueKind.Array } bess)
            {
                foreach (JsonElement unit in bess.EnumerateArray())
                {
                    if (Number(unit, "index") is double index &&
                        Number(unit, "soc") is double soc)
                    {
                        status._bessSoc[(int)index] = soc;
                    }
                }
            }

            if (Child(root, "faults") is JsonElement faults)
                status.ReadFaults(faults);

            return status;
        }

        private void ReadFaults(JsonElement faults)
        {
            if (Number(faults, "active") is double active)
                FaultsActive = (int)active;

            if (Child(faults, "smartLogger") is JsonElement smartLogger)
                SmartLoggerMode = Text(smartLogger, "mode");

            if (Number(faults, "forwardDelayMs") is double delay)
                ForwardDelayMs = (int)delay;

            if (Child(faults, "cb1Open") is { ValueKind: JsonValueKind.True or JsonValueKind.False } cb1)
                Cb1Open = cb1.GetBoolean();

            if (Child(faults, "cb2Open") is { ValueKind: JsonValueKind.True or JsonValueKind.False } cb2)
                Cb2Open = cb2.GetBoolean();

            if (Child(faults, "meterUnits") is { ValueKind: JsonValueKind.Array } meters)
            {
                foreach (JsonElement meter in meters.EnumerateArray())
                {
                    if (Text(meter, "key") is string key &&
                        Text(meter, "mode") is string mode)
                    {
                        _meterModes[key] = mode;
                    }
                }
            }

            if (Child(faults, "devices") is { ValueKind: JsonValueKind.Array } devices)
            {
                foreach (JsonElement device in devices.EnumerateArray())
                {
                    bool commLost = Flag(device, "commLost");
                    bool tripped = Flag(device, "tripped");

                    if (!commLost && !tripped)
                        continue;

                    string unit = Number(device, "unit")?.ToString("0", CultureInfo.InvariantCulture) ?? "?";
                    string name = Text(device, "name") ?? "";

                    _deviceFaults.Add(
                        $"unit {unit} ({name}):" +
                        (commLost ? " commLost" : "") +
                        (tripped ? " tripped" : ""));
                }
            }
        }

        private static JsonElement? Child(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(name, out JsonElement child)
                ? child.Clone()
                : null;

        private static double? Number(JsonElement parent, string name) =>
            Child(parent, name) is { ValueKind: JsonValueKind.Number } value
                ? value.GetDouble()
                : null;

        private static string? Text(JsonElement parent, string name) =>
            Child(parent, name) is { ValueKind: JsonValueKind.String } value
                ? value.GetString()
                : null;

        private static bool Flag(JsonElement parent, string name) =>
            Child(parent, name) is { ValueKind: JsonValueKind.True };
    }
}
