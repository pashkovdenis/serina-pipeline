using Serina.Semantic.Ai.Pipelines.Enumerations;

namespace Serina.Semantic.Ai.Pipelines.Models
{
    public sealed class MessagePayload
    {
        public byte[] Data { get; set; } = Array.Empty<byte>();

        public PayloadType Type { get; set; }

        public string ContentType { get; set; } = string.Empty;

        public string Uri { get; set; } = string.Empty;
    }
}
