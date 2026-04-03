using Microsoft.SemanticKernel.ChatCompletion;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;

namespace Serina.Semantic.Ai.Pipelines.SemanticKernel.Reducers
{
    public sealed class SummarizeReducer : ISerinaReducer
    {
        private int Min = 20;
        private int Max = 35;

        public SummarizeReducer()
        {
        }

        public SummarizeReducer(int min, int max)
        {
            Min = min;
            Max = max;
        }

        public async ValueTask<ChatHistory> ReduceHistory(PipelineContext context, ChatHistory chatHistory, IChatCompletionService chatService)
        {
            ArgumentNullException.ThrowIfNull(chatHistory);
            ArgumentNullException.ThrowIfNull(chatService);

            var reducer = new ChatHistorySummarizationReducer(chatService, Min, Max);
            var reducedMessages = await reducer.ReduceAsync(chatHistory, default);

            if (reducedMessages == null)
            {
                return chatHistory;
            }

            var reducedList = reducedMessages.ToList();
            if (reducedList.Count == 0)
            {
                return chatHistory;
            }

            var systemMessage = chatHistory.FirstOrDefault(message => message.Role == AuthorRole.System);
            var summaryMessage = reducedList.FirstOrDefault(message => message.Role != AuthorRole.System);

            if (systemMessage != null && summaryMessage != null)
            {
                var rebuilt = new ChatHistory();
                rebuilt.AddSystemMessage(systemMessage.Content ?? string.Empty);
                rebuilt.Add(summaryMessage);

                foreach (var message in chatHistory.Where(m => m.Role != AuthorRole.System).TakeLast(2))
                {
                    rebuilt.Add(message);
                }

                return rebuilt;
            }

            return new ChatHistory(reducedList);
        }
    }
}
