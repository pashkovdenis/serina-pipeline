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

        private readonly RateLimitBudget _budget = new();
        private readonly SemaphoreSlim _gate = new(1, 1);

        // быстрая эвристика: если нет своего токенайзера — возьми запасом
        private int EstimateTokens(HttpRequestMessage req, (byte[]? Bytes, string? MediaType, IEnumerable<KeyValuePair<string, IEnumerable<string>>> Headers) buffered)
        {
            // 1) попробуй взять max_output_tokens из JSON
            try
            {
                if (buffered.Bytes is { Length: > 0 } && buffered.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var json = Encoding.UTF8.GetString(buffered.Bytes);
                    if (json.Contains("max_output_tokens"))
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(json, "\"max_output_tokens\"\\s*:\\s*(\\d+)");
                        if (m.Success && int.TryParse(m.Groups[1].Value, out var mo)) return Math.Min(4096, Math.Max(256, mo)) + 256;
                    }
                }
            }
            catch { /* ignore */ }

            // 2) fallback по длине промпта
            var approxPrompt = buffered.Bytes?.Length ?? 0;
            var approxInTokens = approxPrompt / 4; // грубо: 4 байта ~ 1 токен для англ. текста
            return Math.Min(8192, Math.Max(256, approxInTokens + 512));
        }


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
                                  .Or<TaskCanceledException>()
                                  .OrResult(r => TransientCodes.Contains(r.StatusCode) || (int)r.StatusCode >= 500)
                                  .WaitAndRetryAsync(
                                      retryCount: 6,
                                      sleepDurationProvider: (attempt, ctx) =>
                                      {
                                          var resp = ctx.TryGetValue("resp", out var o) ? o as HttpResponseMessage : null;

                                          // Retry-After в секундах
                                          if (resp != null && resp.Headers.TryGetValues("Retry-After", out var vals) &&
                                              int.TryParse(vals.FirstOrDefault(), out var sec))
                                              return TimeSpan.FromSeconds(Math.Clamp(sec, 1, 120));

                                          // если есть reset из x-ratelimit-reset-requests/tokens — можно ориентироваться на ближайший
                                          if (resp != null)
                                          {
                                              var tmpBudget = new RateLimitBudget();
                                              tmpBudget.UpdateFrom(resp);
                                              var waits = new[]
                                              {
                                                tmpBudget.ResetRequestsAt is { } r1 ? r1 - DateTimeOffset.UtcNow : TimeSpan.Zero,
                                                tmpBudget.ResetTokensAt   is { } r2 ? r2 - DateTimeOffset.UtcNow : TimeSpan.Zero
                                              }.Where(t => t > TimeSpan.Zero);
                                              if (waits.Any()) return waits.Min();
                                          }

                                          // иначе — твой джиттер-бэкофф
                                          return JitterBackoff(attempt);
                                      },
                                      onRetryAsync: async (outcome, delay, attempt, ctx) =>
                                      {
                                          var resp = outcome.Result;
                                          if (resp != null)
                                          {
                                              ctx["resp"] = resp; // чтобы sleepDurationProvider видел ответ
                                              _budget.UpdateFrom(resp);
                                              try { await LogFailureAsync(ctx["req"] as HttpRequestMessage, resp); } catch { }
                                          }
                                          var msg = outcome.Exception?.Message ?? (resp != null ? $"HTTP {(int)resp.StatusCode}" : "no response");
                                          Console.WriteLine($"[Polly] Retry {attempt} in {delay.TotalSeconds:F1}s: {msg}");
                                      });

            _policy = retry;
        }
        async Task WaitForBudgetAsync(int needTokens, CancellationToken token)
        {
            // один поток в секцию принятия решения, чтобы не пролететь мимо окна
            await _gate.WaitAsync(token);
            try
            {
                var now = DateTimeOffset.UtcNow;

                if (_budget.RemainingRequests <= 0 && _budget.ResetRequestsAt is { } r1 && r1 > now)
                    await Task.Delay(r1 - now, token);

                if (_budget.RemainingTokens <= needTokens && _budget.ResetTokensAt is { } r2 && r2 > now)
                    await Task.Delay(r2 - now, token);
            }
            finally
            {
                _gate.Release();
            }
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

                    var needTokens = EstimateTokens(req, buffered);
                    await WaitForBudgetAsync(needTokens, token);


                    var resp = await _invoker.SendAsync(req, token).ConfigureAwait(false);
                    
                    _budget.UpdateFrom(resp); 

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

                        var needTokens = EstimateTokens(req, buffered);
                        await WaitForBudgetAsync(needTokens, token);

                        var resp = await _invoker.SendAsync(req, token).ConfigureAwait(false);
                        _budget.UpdateFrom(resp);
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




    #region Helper Dtos 

    /// <summary>
    /// Rate limiter budgeting
    /// </summary>
    public sealed class RateLimitBudget
    {
        public long RemainingRequests { get; private set; } = long.MaxValue;
        public long RemainingTokens { get; private set; } = long.MaxValue;
        public DateTimeOffset? ResetRequestsAt { get; private set; }
        public DateTimeOffset? ResetTokensAt { get; private set; }

        public void UpdateFrom(HttpResponseMessage resp)
        {
            if (resp.Headers.TryGetValues("x-ratelimit-remaining-requests", out var rr) &&
                long.TryParse(rr.FirstOrDefault(), out var rreq)) RemainingRequests = rreq;

            if (resp.Headers.TryGetValues("x-ratelimit-remaining-tokens", out var rt) &&
                long.TryParse(rt.FirstOrDefault(), out var rtok)) RemainingTokens = rtok;

            if (resp.Headers.TryGetValues("x-ratelimit-reset-requests", out var rreqAt) &&
                long.TryParse(rreqAt.FirstOrDefault(), out var secReq)) ResetRequestsAt = DateTimeOffset.UtcNow.AddSeconds(secReq);

            if (resp.Headers.TryGetValues("x-ratelimit-reset-tokens", out var rtokAt) &&
                long.TryParse(rtokAt.FirstOrDefault(), out var secTok)) ResetTokensAt = DateTimeOffset.UtcNow.AddSeconds(secTok);
        }
    } 

    #endregion





}
