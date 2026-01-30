using Google.Apis.CustomSearchAPI.v1.Data;
using Microsoft.SemanticKernel.Agents.History;
using Microsoft.SemanticKernel.ChatCompletion;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;
using Serina.Semantic.Ai.Pipelines.ValueObject;
// Serina.Pipeline.App.SemanticKernel.Reducers.SummarizeReducer
namespace Serina.Semantic.Ai.Pipelines.SemanticKernel.Reducers
{
    /// <summary>
    /// Provides a reducer that summarizes chat history by condensing messages using a chat completion service.
    /// </summary>
    /// <remarks>Use this class to reduce lengthy chat histories into concise summaries, which can help manage
    /// context size in conversational AI pipelines. The summarization process leverages an external chat completion
    /// service and configurable minimum and maximum message limits. This class is typically used within a pipeline to
    /// optimize or truncate chat history before further processing.</remarks>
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

        public async ValueTask<ChatHistory> ReduceHistory(PipelineContext context, ChatHistory chatHistory,
            IChatCompletionService chatService)
        { 
            var reducer = new ChatHistorySummarizationReducer(chatService, Min, Max);

            var reducedMessages = await reducer.ReduceAsync(chatHistory, default);

            if (reducedMessages != default)
            {
               

                var system = context.RequestMessage.History.FirstOrDefault(x => x.Role == MessageRole.System);

                if (system != default)
                {
                    var rebuilded = new ChatHistory();

                    rebuilded.AddSystemMessage(system.Content);

          

                    // 3️⃣ Добавляем ПОСЛЕДНИЕ N сообщений (user/assistant)
                    const int tailSize = 2;

                    var tail = chatHistory
                        .Where(m => m.Role != AuthorRole.System)
                        .TakeLast(tailSize);

                    foreach (var msg in tail)
                    {
                        rebuilded.AddMessage(msg.Role, msg.Content);
                    }

                    rebuilded.Add(reducedMessages.First());

                    return rebuilded;
                }
            }

            var reducedHistory = reducedMessages is null ? chatHistory : new ChatHistory(reducedMessages);

            return reducedHistory;
        }
    }
}