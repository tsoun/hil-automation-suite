using System.IO;
using System.Text.Json;

namespace HilAutomationSuite
{
    // The settings controls bind straight to these properties, so
    // they are saved exactly as shown.
    public class AppSettings : ObservableObject
    {
        // -------------------------------------------------------------
        // IEC-104
        // -------------------------------------------------------------

        // Addresses: defaults from the environment or .env (see
        // LabEnvironment); settings.json overrides them.
        private string _iecIp = LabEnvironment.Get(
            LabEnvironment.IecIpKey, LabEnvironment.PlaceholderIecIp);
        private int _iecPort = 2504;
        private int _iecCommonAddress = 1;
        private int _iecInformationObjectAddress = 50943;

        public string IecIp { get => _iecIp; set => SetProperty(ref _iecIp, value); }
        public int IecPort { get => _iecPort; set => SetProperty(ref _iecPort, value); }
        public int IecCommonAddress { get => _iecCommonAddress; set => SetProperty(ref _iecCommonAddress, value); }
        public int IecInformationObjectAddress { get => _iecInformationObjectAddress; set => SetProperty(ref _iecInformationObjectAddress, value); }

        private SetpointMode _setpointMode = SetpointMode.Random;

        public SetpointMode SetpointMode { get => _setpointMode; set => SetProperty(ref _setpointMode, value); }

        // Random setpoint range in MW
        private double _setpointMinMw = 0.0;
        private double _setpointMaxMw = 2.5;
        private double _sendPeriodSeconds = 15;

        public double SetpointMinMw { get => _setpointMinMw; set => SetProperty(ref _setpointMinMw, value); }
        public double SetpointMaxMw { get => _setpointMaxMw; set => SetProperty(ref _setpointMaxMw, value); }
        public double SendPeriodSeconds { get => _sendPeriodSeconds; set => SetProperty(ref _sendPeriodSeconds, value); }

        // Staircase scenario in MW
        private double _stairStartMw = 0.0;
        private double _stairEndMw = 2.5;
        private double _stairStepMw = 0.5;
        private double _stairHoldSeconds = 60;
        private bool _stairReturnToStart = false;

        public double StairStartMw { get => _stairStartMw; set => SetProperty(ref _stairStartMw, value); }
        public double StairEndMw { get => _stairEndMw; set => SetProperty(ref _stairEndMw, value); }
        public double StairStepMw { get => _stairStepMw; set => SetProperty(ref _stairStepMw, value); }
        public double StairHoldSeconds { get => _stairHoldSeconds; set => SetProperty(ref _stairHoldSeconds, value); }
        public bool StairReturnToStart { get => _stairReturnToStart; set => SetProperty(ref _stairReturnToStart, value); }

        // Custom scenario, one "MW seconds" step per line
        private string _customSteps =
            "# MW   seconds\n" +
            "0      60\n" +
            "1.25   120\n" +
            "2.5    60\n" +
            "0.5    90\n";

        public string CustomSteps { get => _customSteps; set => SetProperty(ref _customSteps, value); }

        // Staircase and custom only
        private bool _scenarioRepeat = false;

        public bool ScenarioRepeat { get => _scenarioRepeat; set => SetProperty(ref _scenarioRepeat, value); }

        // -------------------------------------------------------------
        // Modbus TCP (POI meter M2)
        // -------------------------------------------------------------

        private string _modbusIp = LabEnvironment.Get(
            LabEnvironment.ModbusIpKey, LabEnvironment.PlaceholderSimulatorHostIp);
        private int _modbusPort = 504;
        private int _modbusUnitId = 0;

        public string ModbusIp { get => _modbusIp; set => SetProperty(ref _modbusIp, value); }
        public int ModbusPort { get => _modbusPort; set => SetProperty(ref _modbusPort, value); }
        public int ModbusUnitId { get => _modbusUnitId; set => SetProperty(ref _modbusUnitId, value); }

        // ActivePower, I32, gain 1000, kW
        private int _modbusRegisterAddress = 10126;

        public int ModbusRegisterAddress { get => _modbusRegisterAddress; set => SetProperty(ref _modbusRegisterAddress, value); }

        // -------------------------------------------------------------
        // Simulator HTTP API (scenario events and their restore)
        // -------------------------------------------------------------

        private string _simulatorIp = LabEnvironment.Get(
            LabEnvironment.SimulatorIpKey, LabEnvironment.PlaceholderSimulatorHostIp);
        private int _simulatorPort = 8090;

        public string SimulatorIp { get => _simulatorIp; set => SetProperty(ref _simulatorIp, value); }
        public int SimulatorPort { get => _simulatorPort; set => SetProperty(ref _simulatorPort, value); }

        // -------------------------------------------------------------
        // Recording
        // -------------------------------------------------------------

        // Each run is written to a CSV file in this folder while it
        // runs, so a crash or a forgotten "Save CSV" loses nothing.
        private bool _autoSaveEnabled = true;

        private static readonly string AppDocumentsFolder =
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.MyDocuments),
                "HilAutomationSuite");

        public static readonly string DefaultSaveFolder =
            Path.Combine(AppDocumentsFolder, "saves");

        private string _autoSaveFolder = DefaultSaveFolder;

        public bool AutoSaveEnabled { get => _autoSaveEnabled; set => SetProperty(ref _autoSaveEnabled, value); }
        public string AutoSaveFolder { get => _autoSaveFolder; set => SetProperty(ref _autoSaveFolder, value); }

        // -------------------------------------------------------------
        // Step response analysis
        // -------------------------------------------------------------

        private double _toleranceKw = 50;
        private bool _showToleranceBand = true;

        public double ToleranceKw { get => _toleranceKw; set => SetProperty(ref _toleranceKw, value); }
        public bool ShowToleranceBand { get => _showToleranceBand; set => SetProperty(ref _showToleranceBand, value); }

        private static readonly string FilePath =
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData),
                "HilAutomationSuite",
                "settings.json");

        // Settings written under the tool's former name, IecModbusMonitor.
        private static readonly string LegacyFilePath =
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData),
                "IecModbusMonitor",
                "settings.json");

        public static AppSettings Load()
        {
            try
            {
                // One-time migration from the pre-rename settings file.
                if (!File.Exists(FilePath) && File.Exists(LegacyFilePath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    File.Copy(LegacyFilePath, FilePath);
                }

                if (File.Exists(FilePath))
                {
                    var settings =
                        JsonSerializer.Deserialize<AppSettings>(
                            File.ReadAllText(FilePath))
                        ?? new AppSettings();

                    // Earlier versions recorded straight into
                    // Documents\HilAutomationSuite by default. A folder
                    // the user picked is left alone.
                    if (string.Equals(
                            settings.AutoSaveFolder?.Trim().TrimEnd('\\', '/'),
                            AppDocumentsFolder,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        settings.AutoSaveFolder = DefaultSaveFolder;
                    }

                    return settings;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(
                    $"Could not load settings: {ex.Message}");
            }

            return new AppSettings();
        }

        // For the headless runner, with a settings file given on the
        // command line. Unlike Load() it throws when the file can not be
        // read: a test run must not quietly use other addresses.
        public static AppSettings LoadFrom(string path)
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path))
                ?? throw new InvalidDataException($"{path} is empty.");
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(
                    Path.GetDirectoryName(FilePath)!);

                File.WriteAllText(
                    FilePath,
                    JsonSerializer.Serialize(
                        this,
                        new JsonSerializerOptions
                        {
                            WriteIndented = true
                        }));
            }
            catch (Exception ex)
            {
                Log.Warning(
                    $"Could not save settings: {ex.Message}");
            }
        }
    }
}
