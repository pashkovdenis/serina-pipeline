using Microsoft.SemanticKernel.ChatCompletion;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;
using TiktokenSharp;

namespace Serina.Semantic.Ai.Pipelines.SemanticKernel.Reducers
{
    /// <summary>
    /// Splits oversized user messages into smaller chunks and replaces the original
    /// user/assistant pair with chunked user/assistant exchanges.
    /// </summary>
    public sealed class TokenChunkingReducer : ISerinaReducer
    {
        private readonly int _tokenLimit;
        private readonly TikToken _tokenizer;

        public TokenChunkingReducer(int tokenLimit = 1024)
        {
            _tokenLimit = tokenLimit;
            _tokenizer = TikToken.GetEncoding("cl100k_base");
        }

        public async ValueTask<ChatHistory> ReduceHistory(
            PipelineContext context,
            ChatHistory chatHistory,
            IChatCompletionService chatService)
        {
            ArgumentNullException.ThrowIfNull(chatHistory);
            ArgumentNullException.ThrowIfNull(chatService);

            var newHistory = new ChatHistory();
            var skipAssistantForChunkedUser = false;

            foreach (var entry in chatHistory)
            {
                if (entry.Role == AuthorRole.System)
                {
                    newHistory.Add(entry);
                    skipAssistantForChunkedUser = false;
                    continue;
                }

                if (entry.Role == AuthorRole.User)
                {
                    var content = entry.Content ?? string.Empty;
                    var tokens = _tokenizer.Encode(content);

                    if (tokens.Count <= _tokenLimit)
                    {
                        newHistory.AddUserMessage(content);
                        skipAssistantForChunkedUser = false;
                        continue;
                    }

                    foreach (var chunk in ChunkTokens(tokens, _tokenLimit))
                    {
                        var chunkText = _tokenizer.Decode(chunk);
                        newHistory.AddUserMessage(chunkText);

                        var stream = chatService.GetStreamingChatMessageContentsAsync(
                            newHistory,
                            cancellationToken: CancellationToken.None);

                        var chunkResponses = await ToListAsync(stream);
                        var assistantText = string.Concat(chunkResponses.Select(response => response.Content));

                        if (!string.IsNullOrWhiteSpace(assistantText))
                        {
                            newHistory.AddAssistantMessage(assistantText);
                        }
                    }

                    skipAssistantForChunkedUser = true;
                    continue;
                }

                if (entry.Role == AuthorRole.Assistant)
                {
                    if (skipAssistantForChunkedUser)
                    {
                        skipAssistantForChunkedUser = false;
                        continue;
                    }

                    newHistory.AddAssistantMessage(entry.Content ?? string.Empty);
                    continue;
                }

                newHistory.Add(entry);
                skipAssistantForChunkedUser = false;
            }

            return newHistory;
        }

        private static List<List<int>> ChunkTokens(IReadOnlyList<int> tokens, int size)
        {
            var chunks = new List<List<int>>();

            for (var index = 0; index < tokens.Count; index += size)
            {
                chunks.Add(tokens.Skip(index).Take(size).ToList());
            }

            return chunks;
        }

        private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source, CancellationToken cancellationToken = default)
        {
            var results = new List<T>();

            await foreach (var item in source.WithCancellation(cancellationToken))
            {
                results.Add(item);
            }

            return results;
        }
    }
}
