using Microsoft.SemanticKernel.ChatCompletion;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;

namespace Serina.Semantic.Ai.Pipelines.SemanticKernel.Reducers
{
    public class PairedSlidingWindowReducer : ISerinaReducer
    {
        private readonly int _maxPairCount;

        public PairedSlidingWindowReducer() : this(10)
        {
        }

        public PairedSlidingWindowReducer(int maxPairCount)
        {
            _maxPairCount = maxPairCount;
        }

        public ValueTask<ChatHistory> ReduceHistory(PipelineContext context, ChatHistory chatHistory, IChatCompletionService chatService)
        {
            if (chatHistory == null || chatHistory.Count == 0)
            {
                return ValueTask.FromResult(chatHistory ?? new ChatHistory());
            }

            var systemMessage = chatHistory.FirstOrDefault(message => message.Role == AuthorRole.System);
            var conversation = systemMessage != null && chatHistory.First().Role == AuthorRole.System
                ? chatHistory.Skip(1)
                : chatHistory.AsEnumerable();

            var reducedMessages = conversation
                .TakeLast(_maxPairCount * 2)
                .ToList();

            var reducedHistory = new ChatHistory();

            if (systemMessage != null)
            {
                reducedHistory.Add(systemMessage);
            }

            foreach (var message in reducedMessages)
            {
                reducedHistory.Add(message);
            }

            return ValueTask.FromResult(reducedHistory);
        }
    }
}
