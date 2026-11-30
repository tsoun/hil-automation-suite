using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HilAutomationSuite.Tests
{
    // A stand-in for the simulator's HTTP API on localhost, so the
    // tests never touch the shared lab simulator. It keeps the state
    // the engine cares about and answers like the real one: 200 with
    // {"status":"success"}, or 500 for bad JSON, missing fields and
    // unknown paths.
    public sealed class FakeSimulator : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly object _lock = new();

        public record Request(string Method, string Path, string Body, double AtSeconds);

        private readonly List<Request> _requests = new();
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

        public double FrequencyHz = 50;
        public double VoltageKv = 20;
        public double AuxKw = 50;
        public double AuxKvar = 3;
        public double Irradiance = 100;
        public double CloudVariability = 0;
        public bool PvNoise = true;
        public double Soc = 57.14;

        public Dictionary<string, string> MeterModes = new()
        {
            ["504u0"] = "Normal",
            ["504u1"] = "Normal",
            ["504u2"] = "Normal",
            ["504u3"] = "Normal",
        };

        public bool Cb1Open;
        public int ForwardDelayMs;

        // Faults that were already there, as if someone else injected them.
        public int ForeignFaults;

        // Answer the next POST to this path with 500 (once).
        public string? FailPath;

        // Answer 500 to every POST after this many.
        public int? FailAfterPosts;

        private int _postCount;

        // Hold the answer to POSTs this long.
        public TimeSpan PostDelay = TimeSpan.Zero;

        // Answer 200 with something that is not "success".
        public bool AnswerNotSuccess;

        public FakeSimulator()
        {
            int port = FreePort();

            Port = port;

            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _ = Task.Run(Loop);
        }

        public int Port { get; }

        public IReadOnlyList<Request> Requests
        {
            get
            {
                lock (_lock)
                    return _requests.ToList();
            }
        }

        public IEnumerable<Request> Posts =>
            Requests.Where(r => r.Method == "POST");

        public int FaultsActive =>
            ForeignFaults +
            MeterModes.Values.Count(m => m != "Normal") +
            (Cb1Open ? 1 : 0) +
            (ForwardDelayMs > 0 ? 1 : 0);

        private static int FreePort()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);

            probe.Start();

            int port = ((IPEndPoint)probe.LocalEndpoint).Port;

            probe.Stop();

            return port;
        }

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;

                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch
                {
                    return;
                }

                _ = Task.Run(() => Handle(context));
            }
        }

        private async Task Handle(HttpListenerContext context)
        {
            string body = "";

            using (var reader = new StreamReader(context.Request.InputStream))
                body = await reader.ReadToEndAsync();

            string method = context.Request.HttpMethod;
            string path = context.Request.Url!.AbsolutePath;

            lock (_lock)
                _requests.Add(new Request(method, path, body, _clock.Elapsed.TotalSeconds));

            if (method == "POST" && PostDelay > TimeSpan.Zero)
                await Task.Delay(PostDelay);

            (int code, string json) = Respond(method, path, body);

            byte[] bytes = Encoding.UTF8.GetBytes(json);

            context.Response.StatusCode = code;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;

            await context.Response.OutputStream.WriteAsync(bytes);

            context.Response.Close();
        }

        private (int, string) Respond(string method, string path, string body)
        {
            lock (_lock)
            {
                if (method == "GET" && path == "/status")
                    return (200, StatusJson());

                if (method != "POST")
                    return Error("unknown path");

                _postCount++;

                if (FailAfterPosts is int limit && _postCount > limit)
                    return Error("injected failure");

                if (FailPath == path)
                {
                    FailPath = null;

                    return Error("injected failure");
                }

                JsonObject? json;

                try
                {
                    json = JsonNode.Parse(body) as JsonObject;
                }
                catch (JsonException)
                {
                    return Error("invalid JSON");
                }

                if (json == null)
                    return Error("invalid JSON");

                try
                {
                    switch (path)
                    {
                        case "/set-freq":
                            FrequencyHz = (double)json["frequency"]!;
                            break;

                        case "/set-volt":
                            VoltageKv = (double)json["voltage"]!;
                            break;

                        case "/set-soc":
                            if ((int)json["socIndex"]! != 1)
                                return Error("no such BESS");

                            Soc = (double)json["socValue"]!;
                            break;

                        case "/set-pv-irradiance":
                            Irradiance = (double)json["irradiance"]!;
                            break;

                        case "/set-cloud-variability":
                            CloudVariability = (double)json["variability"]!;
                            break;

                        case "/set-pv-noise":
                            PvNoise = (bool)json["enabled"]!;
                            break;

                        case "/set-aux-load":
                            AuxKw = (double)json["kw"]!;
                            AuxKvar = (double)json["kvar"]!;
                            break;

                        case "/set-working":
                            _ = (int)json["wmIndex"]!;
                            _ = (bool)json["wmState"]!;
                            break;

                        case "/fault":
                            return Fault(json);

                        default:
                            // Includes /write-register.
                            return Error("unknown path");
                    }
                }
                catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException or FormatException)
                {
                    return Error("missing or wrong field");
                }

                return Success();
            }
        }

        private (int, string) Fault(JsonObject json)
        {
            try
            {
                switch ((string)json["action"]!)
                {
                    case "meter":
                        string key = (string)json["meter"]!;

                        if (!MeterModes.ContainsKey(key))
                            return Error("unknown meter");

                        MeterModes[key] = (string)json["mode"]!;
                        break;

                    case "cb":
                        Cb1Open = (bool)json["open"]!;
                        break;

                    case "forwardDelay":
                        ForwardDelayMs = (int)json["delayMs"]!;
                        break;

                    case "clear":
                        foreach (string k in MeterModes.Keys.ToList())
                            MeterModes[k] = "Normal";

                        Cb1Open = false;
                        ForwardDelayMs = 0;
                        ForeignFaults = 0;
                        break;

                    default:
                        return Error("unknown fault action");
                }
            }
            catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException or FormatException)
            {
                return Error("missing or wrong field");
            }

            return Success();
        }

        private (int, string) Success() =>
            AnswerNotSuccess
                ? (200, "{\"status\":\"error\",\"message\":\"nope\"}")
                : (200, "{\"status\":\"success\"}");

        private static (int, string) Error(string message) =>
            (500, "{\"status\":\"error\",\"message\":\"" + message + "\"}");

        // Same shape as the real GET /status, reduced to what matters.
        private string StatusJson()
        {
            var meters = new JsonArray(MeterModes.Select(m =>
                (JsonNode)new JsonObject { ["key"] = m.Key, ["mode"] = m.Value }).ToArray());

            var root = new JsonObject
            {
                ["kpi"] = new JsonObject
                {
                    ["frequencyHz"] = FrequencyHz,
                    ["voltageKv"] = VoltageKv,
                    ["auxKw"] = AuxKw,
                    ["auxKvar"] = AuxKvar,
                    ["soc"] = Math.Round(Soc, 1),
                },
                ["irradiance"] = Irradiance,
                ["cloudVariability"] = CloudVariability,
                ["pvNoise"] = PvNoise,
                ["faults"] = new JsonObject
                {
                    ["active"] = FaultsActive,
                    ["smartLogger"] = new JsonObject { ["mode"] = "Normal", ["delayMs"] = 0 },
                    ["meterUnits"] = meters,
                    ["forwardDelayMs"] = ForwardDelayMs,
                    ["cb1Open"] = Cb1Open,
                    ["cb2Open"] = false,
                    ["devices"] = new JsonArray(),
                },
                ["bess"] = new JsonArray(new JsonObject { ["index"] = 1, ["unit"] = 8, ["soc"] = Soc }),
            };

            return root.ToJsonString();
        }

        public void Dispose() => _listener.Close();
    }
}
