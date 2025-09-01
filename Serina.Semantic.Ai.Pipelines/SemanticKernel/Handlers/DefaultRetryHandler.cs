using Polly;
using Polly.Retry; 
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Serina.Semantic.Ai.Pipelines.SemanticKernel.Handlers
{
    public sealed class SemanticKernelHandler : DelegatingHandler
    {
        private readonly SemanticKernelOptions _options;
        private readonly IAsyncPolicy<HttpResponseMessage> _policy;

        // our own invoker (bypasses outer HttpClient.Timeout)
        private readonly HttpMessageInvoker _invoker;

        // tune as needed
        private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromMinutes(10);
        private static readonly HttpStatusCode[] TransientCodes =
        {
            HttpStatusCode.RequestTimeout,        // 408
            HttpStatusCode.BadGateway,            // 502
            HttpStatusCode.ServiceUnavailable,    // 503
            HttpStatusCode.GatewayTimeout,        // 504
            (HttpStatusCode)429        ,           // TooManyRequests,
            HttpStatusCode.GatewayTimeout,
            HttpStatusCode.InternalServerError
        };

     
        // backoff с джиттером (без дикой экспоненты)
        static readonly Random _rng = new();
        static TimeSpan JitterBackoff(int attempt) // attempt: 1..N
        {
            var baseDelay = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(attempt, 6))); // до 64с
            var jitter = TimeSpan.FromMilliseconds(_rng.Next(0, 800));
            return baseDelay + jitter;
        }

        static async Task LogFailureAsync(HttpRequestMessage req, HttpResponseMessage resp)
        {
            string bodySnippet = "";
            try
            {
                var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                bodySnippet = body.Length > 512 ? body.Substring(0, 512) + "…" : body;
            }
            catch { /* ignore */ }

            Console.WriteLine($"[HTTP] {req.Method} {req.RequestUri} -> {(int)resp.StatusCode} {resp.ReasonPhrase} | {bodySnippet}");
        }

        static void LogSend(HttpRequestMessage req, string tag) =>

            Console.WriteLine($"[{tag}] {req.Method} {req.RequestUri}");

        public SemanticKernelHandler(SemanticKernelOptions options, HttpMessageHandler? innerHandler = null)
    : base(innerHandler ?? new HttpClientHandler())
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));

            var sockets = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
                KeepAlivePingDelay = TimeSpan.FromSeconds(510),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(515),
                EnableMultipleHttp2Connections = true
            };
            _invoker = new HttpMessageInvoker(sockets, disposeHandler: true);

            var retry = Policy<HttpResponseMessage>
                .Handle<HttpRequestException>()
                .Or<TaskCanceledException>() // наши внутряние таймауты дадут TaskCanceledException
                .OrResult(r => (int)r.StatusCode >= 400 || TransientCodes.Contains(r.StatusCode))
                .WaitAndRetryAsync(
                    retryCount: 6,
                    sleepDurationProvider: attempt => JitterBackoff(attempt),
                    onRetryAsync: async (outcome, delay, attempt, ctx) =>
                    {
                        var msg = outcome.Exception?.Message
                                  ?? $"HTTP {(int)outcome.Result.StatusCode}";
                        Console.WriteLine($"[Polly] Retry {attempt} in {delay.TotalSeconds:F1}s: {msg}");
                        if (outcome.Result != null && outcome.Result.Content != null)
                        {
                            // полезно видеть, ЧТО вернулось при 5xx/429
                            try { await LogFailureAsync(ctx["req"] as HttpRequestMessage, outcome.Result); } catch { }
                        }
                    });

            _policy = retry;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var buffered = await BufferContentAsync(request.Content, ct);
            var baseTemplate = await CloneWithoutContentAsync(request);
            baseTemplate.Version = HttpVersion.Version11;

            using var primaryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            primaryCts.CancelAfter(PerRequestTimeout);

            // PRIMARY
            try
            {
                var primary = await _policy.ExecuteAsync(async token =>
                {
                    using var req = await CloneWithContentAsync(baseTemplate, buffered, token);
                    // прокинем req в контекст Polly, чтобы onRetry мог его логировать
                    Context pollyCtx = new Context();
                    pollyCtx["req"] = req;
                    LogSend(req, "Primary");
                    var resp = await _invoker.SendAsync(req, token).ConfigureAwait(false);

                    // Если ответ неуспешный и НЕ подпадает под ретра — залогируем сейчас
                    if (!resp.IsSuccessStatusCode &&
                        !((int)resp.StatusCode >= 500 || TransientCodes.Contains(resp.StatusCode)))
                    {
                        await LogFailureAsync(req, resp).ConfigureAwait(false);
                    }

                    return resp;
                }, primaryCts.Token).ConfigureAwait(false);

                if (primary.IsSuccessStatusCode) return primary;
                primary.Dispose();
            }
            catch (TaskCanceledException) when (ct.IsCancellationRequested)
            {
                // отменили извне — не наша зона ответственности
                throw;
            }
            catch (TaskCanceledException ex)
            {
                Console.WriteLine($"[Timeout] Primary exceeded {PerRequestTimeout}. {ex.Message}");
            }

            // FALLBACKS
            foreach (var model in _options.Models.Where(m => !string.IsNullOrEmpty(m.FallbackEndpoint)))
            {
                using var fbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                fbCts.CancelAfter(PerRequestTimeout);

                try
                {
                    var fb = await _policy.ExecuteAsync(async token =>
                    {
                        using var req = await CloneWithContentAsync(baseTemplate, buffered, token);
                        req.RequestUri = new Uri(model.FallbackEndpoint);
                        req.Headers.Remove("Authorization");
                        if (!string.IsNullOrEmpty(model.Key))
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", model.Key);

                        LogSend(req, "Fallback");
                        var resp = await _invoker.SendAsync(req, token).ConfigureAwait(false);

                        if (!resp.IsSuccessStatusCode &&
                            !((int)resp.StatusCode >= 500 || TransientCodes.Contains(resp.StatusCode)))
                        {
                            await LogFailureAsync(req, resp).ConfigureAwait(false);
                        }

                        return resp;
                    }, fbCts.Token).ConfigureAwait(false);

                    if (fb.IsSuccessStatusCode) return fb;
                    fb.Dispose();
                }
                catch (TaskCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (TaskCanceledException ex)
                {
                    Console.WriteLine($"[Timeout] Fallback exceeded {PerRequestTimeout}. {ex.Message}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Fallback] {ex.GetType().Name}: {ex.Message}");
                }
            }

            throw new HttpRequestException("All models failed.");
        }
        // ---------- helpers ----------

        private static async Task<(byte[]? Bytes, string? MediaType, IEnumerable<KeyValuePair<string, IEnumerable<string>>> Headers)>
            BufferContentAsync(HttpContent? content, CancellationToken ct)
        {
            if (content == null) return (null, null, Array.Empty<KeyValuePair<string, IEnumerable<string>>>());

            var bytes = await content.ReadAsByteArrayAsync(ct);
            var mediaType = content.Headers.ContentType?.ToString();
            var headers = content.Headers
                .Where(h => !h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return (bytes, mediaType, headers);
        }

        private static Task<HttpRequestMessage> CloneWithoutContentAsync(HttpRequestMessage original)
        {
            var clone = new HttpRequestMessage(original.Method, original.RequestUri)
            {
                Version = original.Version,
                VersionPolicy = original.VersionPolicy
            };

            foreach (var h in original.Headers)
                clone.Headers.TryAddWithoutValidation(h.Key, h.Value);

            foreach (var p in original.Options)
                clone.Options.Set(new HttpRequestOptionsKey<object?>(p.Key), p.Value);

            return Task.FromResult(clone);
        }

        private static async Task<HttpRequestMessage> CloneWithContentAsync(
            HttpRequestMessage template,
            (byte[]? Bytes, string? MediaType, IEnumerable<KeyValuePair<string, IEnumerable<string>>> Headers) buffered,
            CancellationToken _)
        {
            var clone = await CloneWithoutContentAsync(template);

            if (buffered.Bytes is { Length: > 0 })
            {
                var content = new ByteArrayContent(buffered.Bytes);
                if (!string.IsNullOrEmpty(buffered.MediaType))
                    content.Headers.ContentType = MediaTypeHeaderValue.Parse(buffered.MediaType);

                foreach (var h in buffered.Headers)
                    content.Headers.TryAddWithoutValidation(h.Key, h.Value);

                clone.Content = content;
            }

            return clone;
        }
    }
}
