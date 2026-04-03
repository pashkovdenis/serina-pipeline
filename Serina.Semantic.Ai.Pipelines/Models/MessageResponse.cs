using System.Text;

namespace Serina.Semantic.Ai.Pipelines.Models
{
    public sealed record MessageResponse
    {
        private readonly StringBuilder _responseBuilder = new StringBuilder();

        public List<RequestMessage> RequestMessages { get; set; } = new();

        public DateTime Created { get; } = DateTime.UtcNow;

        public string Content => _responseBuilder.ToString();

        public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public string ModelId { get; set; } = string.Empty;

        public MessagePayload Payload { get; set; } = default!;


        public int TotalTokens { get; set; }

        public bool IsDone { get; set; }


        public void AddContent(string part)
        {
            _responseBuilder.Append(part);
        }

    }
}
