using System.Globalization;

namespace HilAutomationSuite.Runner
{
    // Exit codes. 0 is the only success.
    public static class ExitCode
    {
        public const int Pass = 0;

        // The run was fine but a criterion failed.
        public const int CriteriaFailed = 1;

        // Wrong command line, unreadable or invalid scenario / criteria /
        // settings, or events without --confirm. Nothing was sent.
        public const int Usage = 2;

        // The run did not go as scripted: unreachable simulator, an event
        // the simulator refused, no data, interrupted, timeout.
        public const int RunFailed = 3;

        // The simulator could not be put back (or not verified). The most
        // serious: somebody has to look at the simulator.
        public const int RestoreFailed = 4;
    }

    public sealed class UsageException : Exception
    {
        public UsageException(string message)
            : base(message)
        {
        }
    }

    // The command line. Values that are not given stay null and come
    // from the settings file (the same settings.json as the GUI).
    public sealed class RunnerOptions
    {
        public const string Usage = """
            HilAutomationSuite.Runner <scenario.txt> [options]

            Runs a scenario (Custom syntax, see docs/SCENARIOS.md) without the GUI, records
            <name>.csv, <name>_events.csv and <name>_result.json, and exits with
            0 pass, 1 criteria failed, 2 usage / invalid input, 3 run failed, 4 simulator not restored.

            Options
              --criteria <file>      pass / fail criteria (JSON, see criteria/T01.json)
              --confirm              REQUIRED when the scenario has simulator events (@...):
                                     without it the plan is printed and nothing is sent
              --dry-run              check the scenario, print the plan (GET /status only),
                                     send nothing and exit 0
              --settings <file>      settings.json (default: %APPDATA%\HilAutomationSuite\settings.json)
              --output <folder>      where the files go (default: ./results)
              --name <name>          file name without extension (default: scenario name + time)
              --tail <seconds>       recording after the scenario has finished (default 5)
              --tolerance <kW>       settling band (default: criteria file, else settings)
              --startup-timeout <s>  give up if the first setpoint / sample does not come (default 30)
              --verbose              also print protocol details

            Addresses (default: from the settings; IPs not in the settings come from
            HIL_IEC_IP, HIL_MODBUS_IP, HIL_SIMULATOR_IP in the environment or in .env)
              --iec-ip <ip>  --iec-port <n>
              --modbus-ip <ip>  --modbus-port <n>  --modbus-unit <n>  --modbus-register <n>
              --sim-ip <ip>  --sim-port <n>  --sim-timeout <seconds>
            """;

        public string ScenarioPath { get; private set; } = "";

        public string? CriteriaPath { get; private set; }
        public bool Confirm { get; private set; }
        public bool DryRun { get; private set; }
        public bool Verbose { get; private set; }
        public bool Help { get; private set; }
        public string? SettingsPath { get; private set; }
        public string OutputFolder { get; private set; } = "results";
        public string? Name { get; private set; }
        public double TailSeconds { get; private set; } = 5;
        public double? ToleranceKw { get; private set; }
        public double StartupTimeoutSeconds { get; private set; } = 30;

        public string? IecIp { get; private set; }
        public int? IecPort { get; private set; }
        public string? ModbusIp { get; private set; }
        public int? ModbusPort { get; private set; }
        public int? ModbusUnit { get; private set; }
        public int? ModbusRegister { get; private set; }
        public string? SimIp { get; private set; }
        public int? SimPort { get; private set; }
        public double SimTimeoutSeconds { get; private set; } = SimulatorClient.DefaultTimeout.TotalSeconds;

        public static RunnerOptions Parse(string[] args)
        {
            var options = new RunnerOptions();

            string? scenario = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];

                if (!arg.StartsWith("--") && arg != "-h" && arg != "-?")
                {
                    if (scenario != null)
                        throw new UsageException($"Only one scenario file is allowed, got \"{scenario}\" and \"{arg}\".");

                    scenario = arg;
                    continue;
                }

                // --name=value or --name value
                string name = arg;
                string? inline = null;

                int equals = arg.IndexOf('=');

                if (equals > 0)
                {
                    name = arg[..equals];
                    inline = arg[(equals + 1)..];
                }

                string Value()
                {
                    if (inline != null)
                        return inline;

                    if (i + 1 >= args.Length)
                        throw new UsageException($"{name} needs a value.");

                    return args[++i];
                }

                switch (name)
                {
                    case "-h":
                    case "-?":
                    case "--help":
                        options.Help = true;
                        break;

                    case "--confirm": options.Confirm = true; break;
                    case "--dry-run": options.DryRun = true; break;
                    case "--verbose": options.Verbose = true; break;

                    case "--criteria": options.CriteriaPath = Value(); break;
                    case "--settings": options.SettingsPath = Value(); break;
                    case "--output": options.OutputFolder = Value(); break;
                    case "--name": options.Name = Value(); break;

                    case "--tail": options.TailSeconds = Number(name, Value(), min: 0); break;
                    case "--tolerance": options.ToleranceKw = Number(name, Value(), min: 0); break;
                    case "--startup-timeout": options.StartupTimeoutSeconds = Number(name, Value(), min: 1); break;
                    case "--sim-timeout": options.SimTimeoutSeconds = Number(name, Value(), min: 0.1); break;

                    case "--iec-ip": options.IecIp = Value(); break;
                    case "--iec-port": options.IecPort = Port(name, Value()); break;
                    case "--modbus-ip": options.ModbusIp = Value(); break;
                    case "--modbus-port": options.ModbusPort = Port(name, Value()); break;
                    case "--modbus-unit": options.ModbusUnit = Whole(name, Value(), 0, 255); break;
                    case "--modbus-register": options.ModbusRegister = Whole(name, Value(), 0, 65535); break;
                    case "--sim-ip": options.SimIp = Value(); break;
                    case "--sim-port": options.SimPort = Port(name, Value()); break;

                    default:
                        throw new UsageException($"Unknown option {name}. Use --help.");
                }
            }

            if (options.Help)
                return options;

            options.ScenarioPath = scenario
                ?? throw new UsageException("Give the scenario file. Use --help.");

            return options;
        }

        private static double Number(string option, string text, double min)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                double.IsNaN(value) || double.IsInfinity(value) || value < min)
            {
                throw new UsageException($"{option}: \"{text}\" is not a number of at least {min}.");
            }

            return value;
        }

        private static int Whole(string option, string text, int min, int max)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ||
                value < min || value > max)
            {
                throw new UsageException($"{option}: \"{text}\" is not a whole number from {min} to {max}.");
            }

            return value;
        }

        private static int Port(string option, string text) => Whole(option, text, 1, 65535);
    }
}
