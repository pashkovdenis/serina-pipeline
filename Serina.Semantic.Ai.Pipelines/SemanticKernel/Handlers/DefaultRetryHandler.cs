using Polly;
using Polly.Retry; 
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Serina.Semantic.Ai.Pipelines.SemanticKernel.Handlers
{
    public sealed class SemanticKernelHandler : DelegatingHandler
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(2);

        public SemanticKernelHandler(HttpMessageHandler? inner = null)
            : base(inner ?? new HttpClientHandler())
        {
        }

        private static bool IsStreaming(HttpRequestMessage request)
        {
            return request.Headers.Accept.Any(h =>
                h.MediaType?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct)
        {
            // 🔥 STREAMING — без Polly, без retry
            if (IsStreaming(request))
            {
                return await base.SendAsync(request, ct);
            }

            // ---------- NON-STREAMING ----------
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RequestTimeout);

            var retryPolicy = Policy<HttpResponseMessage>
                .HandleResult(r =>
                    r.StatusCode == HttpStatusCode.TooManyRequests ||
                    (int)r.StatusCode >= 500)
                .WaitAndRetryAsync(
                    retryCount: 5,
                    sleepDurationProvider: (attempt, outcome, _) =>
                    {
                        var resp = outcome.Result;

                        if (resp != null &&
                            resp.Headers.TryGetValues("Retry-After", out var values) &&
                            int.TryParse(values.FirstOrDefault(), out var seconds))
                        {
                            return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60));
                        }

                        return TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt)));
                    },
                    onRetryAsync: async (outcome, delay, attempt, _) =>
                    {
                        var status = outcome.Result?.StatusCode;
                        Console.WriteLine(
                            $"[Retry] attempt={attempt} delay={delay.TotalSeconds:F1}s status={status}");
                        await Task.CompletedTask;
                    });

            var response = await retryPolicy.ExecuteAsync(
                async token =>
                {
                    Console.WriteLine($"[HTTP] {request.Method} {request.RequestUri}");
                    return await base.SendAsync(request, token);
                },
                cts.Token
            );

            return response;
        }
    }



}
