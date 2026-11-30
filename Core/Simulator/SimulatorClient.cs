using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace HilAutomationSuite
{
    // Outcome of one request. HttpStatus is null when there was no
    // answer at all (timeout, connection refused).
    public sealed record SimulatorResponse(
        bool Success,
        int? HttpStatus,
        string Body,
        string? Error,
        double DurationMs)
    {
        // "HTTP 200 success" / "HTTP 500: ..." / "no answer: ..." for
        // logs and the events file.
        public string Summary =>
            Success
                ? $"HTTP {HttpStatus} success"
                : HttpStatus is int code
                    ? $"HTTP {code}: {Error}"
                    : $"no answer: {Error}";
    }

    public sealed record StatusResult(
        bool Success,
        SimulatorStatus? Status,
        int? HttpStatus,
        string? Error);

    // HTTP client for the simulator's API (default port 8090).
    //
    // - Only the actions of SimulatorAction can be posted.
    // - The answer is checked twice: the HTTP code must be 200 and the
    //   JSON must say "status":"success". A 500 (bad JSON, missing
    //   field, unknown path, unhandled error) is a failure.
    // - Every call has a timeout, and nothing is retried: a POST may
    //   have been applied even when the answer is lost.
    public sealed class SimulatorClient : IDisposable
    {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

        private readonly HttpClient _http;

        public SimulatorClient(
            string host,
            int port,
            TimeSpan? timeout = null,
            HttpMessageHandler? handler = null)
        {
            BaseAddress = new Uri($"http://{host}:{port}/");

            Timeout = timeout ?? DefaultTimeout;

            _http = handler != null
                ? new HttpClient(handler, disposeHandler: false)
                : new HttpClient();

            _http.BaseAddress = BaseAddress;
            _http.Timeout = Timeout;

            // A new connection per request: events are seconds apart, and
            // a pooled connection the simulator has closed would fail a
            // POST that must not be retried.
            _http.DefaultRequestHeaders.ConnectionClose = true;
        }

        public Uri BaseAddress { get; }

        public TimeSpan Timeout { get; }

        public async Task<SimulatorResponse> PostAsync(
            SimulatorAction action,
            CancellationToken cancellationToken = default)
        {
            string? invalid = action.Validate();

            if (invalid != null)
            {
                // Never sent.
                return new SimulatorResponse(
                    false, null, "", $"invalid action: {invalid}", 0);
            }

            var stopwatch = Stopwatch.StartNew();

            try
            {
                using var content = new StringContent(
                    action.ToJson(),
                    Encoding.UTF8,
                    "application/json");

                using HttpResponseMessage response = await _http
                    .PostAsync(action.Endpoint.TrimStart('/'), content, cancellationToken)
                    .ConfigureAwait(false);

                string body = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);

                return CheckAnswer(response.StatusCode, body, stopwatch);
            }
            catch (Exception ex) when (ex is not OperationCanceledException ||
                                       !cancellationToken.IsCancellationRequested)
            {
                return new SimulatorResponse(
                    false, null, "", Describe(ex), stopwatch.Elapsed.TotalMilliseconds);
            }
        }

        public async Task<StatusResult> GetStatusAsync(
            CancellationToken cancellationToken = default)
        {
            try
            {
                using HttpResponseMessage response = await _http
                    .GetAsync("status", cancellationToken)
                    .ConfigureAwait(false);

                string body = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    return new StatusResult(
                        false,
                        null,
                        (int)response.StatusCode,
                        $"HTTP {(int)response.StatusCode}: {Excerpt(body)}");
                }

                // GET /status is the status itself, it has no
                // "status":"success" field.
                return new StatusResult(
                    true,
                    SimulatorStatus.Parse(body),
                    (int)response.StatusCode,
                    null);
            }
            catch (JsonException ex)
            {
                return new StatusResult(false, null, 200, $"invalid JSON: {ex.Message}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException ||
                                       !cancellationToken.IsCancellationRequested)
            {
                return new StatusResult(false, null, null, Describe(ex));
            }
        }

        private static SimulatorResponse CheckAnswer(
            HttpStatusCode code,
            string body,
            Stopwatch stopwatch)
        {
            int http = (int)code;
            double ms = stopwatch.Elapsed.TotalMilliseconds;

            if (code != HttpStatusCode.OK)
                return new SimulatorResponse(false, http, body, Excerpt(body), ms);

            try
            {
                using JsonDocument document = JsonDocument.Parse(body);

                JsonElement root = document.RootElement;

                string? status =
                    root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("status", out JsonElement value) &&
                    value.ValueKind == JsonValueKind.String
                        ? value.GetString()
                        : null;

                return status == "success"
                    ? new SimulatorResponse(true, http, body, null, ms)
                    : new SimulatorResponse(
                        false,
                        http,
                        body,
                        $"status is {(status == null ? "missing" : $"\"{status}\"")}: {Excerpt(body)}",
                        ms);
            }
            catch (JsonException)
            {
                return new SimulatorResponse(
                    false, http, body, $"answer is not JSON: {Excerpt(body)}", ms);
            }
        }

        private string Describe(Exception ex) =>
            ex is TaskCanceledException or OperationCanceledException
                ? $"timeout after {Timeout.TotalSeconds:0.#} s"
                : ex.InnerException?.Message ?? ex.Message;

        private static string Excerpt(string body)
        {
            string text = body.Trim().ReplaceLineEndings(" ");

            return text.Length <= 300 ? text : text[..300] + "...";
        }

        public void Dispose() => _http.Dispose();
    }
}
