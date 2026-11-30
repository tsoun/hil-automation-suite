using System.IO;
using System.Runtime.InteropServices;

namespace HilAutomationSuite.Runner
{
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            RunnerOptions options;

            try
            {
                options = RunnerOptions.Parse(args);
            }
            catch (UsageException ex)
            {
                Console.Error.WriteLine($"ERROR: {ex.Message}");
                Console.Error.WriteLine();
                Console.Error.WriteLine(RunnerOptions.Usage);

                return ExitCode.Usage;
            }

            if (options.Help)
            {
                Console.WriteLine(RunnerOptions.Usage);

                return ExitCode.Pass;
            }

            // Ctrl+C, closing the console and SIGTERM end the run in an
            // orderly way, so the simulator is restored.
            using var abort = new CancellationTokenSource();

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;

                abort.Cancel();
            };

            using PosixSignalRegistration term = PosixSignalRegistration.Create(
                PosixSignal.SIGTERM, context => { context.Cancel = true; abort.Cancel(); });

            using PosixSignalRegistration hangup = PosixSignalRegistration.Create(
                PosixSignal.SIGHUP, context => { context.Cancel = true; abort.Cancel(); });

            try
            {
                return await ExecuteAsync(options, abort.Token);
            }
            catch (UsageException ex)
            {
                Console.Error.WriteLine($"ERROR: {ex.Message}");

                return ExitCode.Usage;
            }
        }

        private static async Task<int> ExecuteAsync(
            RunnerOptions options,
            CancellationToken abort)
        {
            // ---- scenario -----------------------------------------------

            if (!File.Exists(options.ScenarioPath))
                throw new UsageException($"Scenario file not found: {options.ScenarioPath}");

            if (!ScenarioParser.TryParse(
                    File.ReadAllText(options.ScenarioPath),
                    out ScenarioDefinition scenario,
                    out string scenarioError))
            {
                throw new UsageException($"{options.ScenarioPath}: {scenarioError}");
            }

            // ---- criteria -----------------------------------------------

            RunCriteria? criteria = null;

            if (options.CriteriaPath != null)
            {
                if (!File.Exists(options.CriteriaPath))
                    throw new UsageException($"Criteria file not found: {options.CriteriaPath}");

                try
                {
                    criteria = RunCriteria.Load(options.CriteriaPath);
                }
                catch (CriteriaException ex)
                {
                    throw new UsageException(ex.Message);
                }
            }

            // ---- settings, then the command line on top -----------------

            AppSettings settings;

            if (options.SettingsPath != null)
            {
                try
                {
                    settings = AppSettings.LoadFrom(options.SettingsPath);
                }
                catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException)
                {
                    throw new UsageException($"Settings file {options.SettingsPath}: {ex.Message}");
                }
            }
            else
            {
                settings = AppSettings.Load();
            }

            RunnerSettings run = Resolve(options, settings, criteria);

            // ---- check, show the plan, then run -------------------------

            var runner = new ScenarioRunner(options, run, scenario, criteria, Console.Out);

            (int? exit, ScenarioEventEngine? engine) = await runner.PrepareAsync();

            if (exit != null)
                return exit.Value;

            return await runner.RunAsync(engine, abort);
        }

        private static RunnerSettings Resolve(
            RunnerOptions options,
            AppSettings settings,
            RunCriteria? criteria)
        {
            string Text(string? cli, string fromSettings, string what)
            {
                string value = (cli ?? fromSettings).Trim();

                if (value.Length == 0)
                    throw new UsageException($"No {what} address in the settings or on the command line.");

                return value;
            }

            return new RunnerSettings(
                Text(options.IecIp, settings.IecIp, "IEC-104"),
                options.IecPort ?? settings.IecPort,
                (ushort)settings.IecCommonAddress,
                (uint)settings.IecInformationObjectAddress,
                Text(options.ModbusIp, settings.ModbusIp, "Modbus"),
                options.ModbusPort ?? settings.ModbusPort,
                (byte)(options.ModbusUnit ?? settings.ModbusUnitId),
                (ushort)(options.ModbusRegister ?? settings.ModbusRegisterAddress),
                Text(options.SimIp, settings.SimulatorIp, "simulator"),
                options.SimPort ?? settings.SimulatorPort,
                TimeSpan.FromSeconds(options.SimTimeoutSeconds),
                options.ToleranceKw ?? criteria?.ToleranceKw ?? settings.ToleranceKw);
        }
    }
}
