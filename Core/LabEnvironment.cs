using System.IO;

namespace HilAutomationSuite
{
    // The lab's network addresses are kept out of the repository. They
    // come from environment variables or from a .env file (KEY=VALUE per
    // line, not committed; .env.example is the template) and are only the
    // defaults: settings saved by the GUI and the runner's command line
    // still win. Without either, the defaults are from 192.0.2.0/24, the
    // range reserved for documentation (RFC 5737), which reaches nothing.
    public static class LabEnvironment
    {
        public const string IecIpKey = "HIL_IEC_IP";
        public const string ModbusIpKey = "HIL_MODBUS_IP";
        public const string SimulatorIpKey = "HIL_SIMULATOR_IP";

        public const string PlaceholderIecIp = "192.0.2.10";
        public const string PlaceholderSimulatorHostIp = "192.0.2.20";

        public const string FileName = ".env";

        private static readonly Lazy<(string? Path, IReadOnlyDictionary<string, string> Values)> File =
            new(Load);

        // The .env file that was read, or null when there is none.
        public static string? FilePath => File.Value.Path;

        // An environment variable, else the .env file, else the fallback.
        public static string Get(string key, string fallback)
        {
            string? fromEnvironment = Environment.GetEnvironmentVariable(key);

            if (!string.IsNullOrWhiteSpace(fromEnvironment))
                return fromEnvironment.Trim();

            if (File.Value.Values.TryGetValue(key, out string? fromFile) &&
                fromFile.Length > 0)
            {
                return fromFile;
            }

            return fallback;
        }

        // The working directory first (dotnet run from the repository),
        // then the program's folder (the GUI build copies .env there).
        private static (string?, IReadOnlyDictionary<string, string>) Load()
        {
            var folders = new[] { Environment.CurrentDirectory, AppContext.BaseDirectory };

            foreach (string folder in folders)
            {
                string path = Path.GetFullPath(Path.Combine(folder, FileName));

                if (!System.IO.File.Exists(path))
                    continue;

                try
                {
                    return (path, Parse(System.IO.File.ReadAllLines(path)));
                }
                catch (Exception ex)
                {
                    Log.Warning($"Could not read {path}: {ex.Message}");
                }
            }

            return (null, new Dictionary<string, string>());
        }

        // KEY=VALUE per line. Blank lines and lines starting with # are
        // skipped, "export " in front of the key is allowed, quotes around
        // the value are removed and " #" starts a comment after an
        // unquoted value.
        public static Dictionary<string, string> Parse(IEnumerable<string> lines)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in lines)
            {
                string line = raw.Trim();

                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                if (line.StartsWith("export ", StringComparison.Ordinal))
                    line = line["export ".Length..].TrimStart();

                int equals = line.IndexOf('=');

                if (equals <= 0)
                    continue;

                string key = line[..equals].Trim();
                string value = line[(equals + 1)..].Trim();

                bool quoted =
                    value.Length >= 2 &&
                    ((value[0] == '"' && value[^1] == '"') ||
                     (value[0] == '\'' && value[^1] == '\''));

                if (quoted)
                {
                    value = value[1..^1];
                }
                else
                {
                    int comment = value.IndexOf(" #", StringComparison.Ordinal);

                    if (comment >= 0)
                        value = value[..comment].TrimEnd();
                }

                values[key] = value;
            }

            return values;
        }
    }
}
