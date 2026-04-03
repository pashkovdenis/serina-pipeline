using Microsoft.SemanticKernel.ChatCompletion;

namespace Serina.Semantic.Ai.Pipelines.Models
{
    public sealed class PipelineContext
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public List<ContextAttributes> Attributes { get; set; } = new();

        public RequestMessage RequestMessage { get; set; } = default!;

        public MessageResponse Response { get; set; } = default!;

        public bool EnableFunctions { get; set; }

        public bool AutoFunction { get; set; }


        public ChatHistory ChatHistory { get; set; } = new();

    }


    /// <summary>
    /// Session attribute  such as address time context mood etc 
    /// </summary>
    public sealed class ContextAttributes
    {
        public string Key { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;

        public override string ToString() => $"{Key} => {Value}";
    }
}
