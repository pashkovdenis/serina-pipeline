namespace Serina.Semantic.Ai.Pipelines.SemanticKernel
{
    public class ProxyOpenAIHandler : HttpClientHandler
    {
        private string _proxyUrl = string.Empty;
        private string _apiKey = string.Empty;


        public ProxyOpenAIHandler()
        {

        }

        public ProxyOpenAIHandler(string proxyUrl, string apiKey)
        {
            _proxyUrl = proxyUrl;
            _apiKey = apiKey;

        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(_proxyUrl) &&
                request.RequestUri != null &&
                request.RequestUri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase))
            {
                request.RequestUri = new Uri($"{_proxyUrl}{request.RequestUri.PathAndQuery}");
            }


            return base.SendAsync(request, cancellationToken);
        }
    }

}
