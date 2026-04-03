using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using OllamaSharp.Models.Chat;
using OpenAI.Chat;
using Serina.Semantic.Ai.Pipelines.Enumerations;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;
using System.Diagnostics;

#pragma warning disable SKEXP0001
#pragma warning disable SKEXP0050
#pragma warning disable SKEXP0070

namespace Serina.Semantic.Ai.Pipelines.Steps.Chat
{
    public sealed class StreamingChatStep : BaseStep, IPipelineStep
    {
        private readonly IPipelineStream _pipeStream;

        public StreamingChatStep(IPipelineStream pipeStream)
        {
            _pipeStream = pipeStream;
        }

        public override async ValueTask<PipelineContext> ExecuteStepAsync(PipelineContext context, CancellationToken token)
        {
            var request = context.RequestMessage ?? throw new InvalidOperationException("Pipeline context must contain a request message.");

            await PrepareHistoryAsync(context);
            await base.ExecuteStepAsync(context, token);

            var kernel = GetKernel();
            var chatService = kernel.GetRequiredService<IChatCompletionService>();

            var executionSettings = _inferenceOptions?.ToExecutionSettings() ?? new OpenAIPromptExecutionSettings
            {
                ToolCallBehavior = context.EnableFunctions ? ToolCallBehavior.AutoInvokeKernelFunctions : null,
                Temperature = request.Temperature,
                ModelId = request.model ?? null,
                FunctionChoiceBehavior = context.AutoFunction ? FunctionChoiceBehavior.Auto(options: new FunctionChoiceBehaviorOptions
                {
                    AllowConcurrentInvocation = true,
                    AllowParallelCalls = true
                }) : null,
            };

            context.ChatHistory = await ExecuteReduceAsync(context, context.ChatHistory, chatService);

            if (request.History != null && request.History.Length > context.ChatHistory.Count)
            {
                context.RequestMessage = request with
                {
                    History = ConvertToRequestMessages(context.ChatHistory, request.ChatId)
                };

                await PrepareHistoryAsync(context);
            }

            context.Response = new MessageResponse();

            using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            streamCts.CancelAfter(TimeSpan.FromSeconds(60));

            IAsyncEnumerator<StreamingChatMessageContent>? enumerator = null;

            try
            {
                var stream = chatService.GetStreamingChatMessageContentsAsync(
                    context.ChatHistory,
                    executionSettings,
                    kernel: kernel);

                enumerator = stream.GetAsyncEnumerator(streamCts.Token);

                while (await enumerator.MoveNextAsync())
                {
                    var update = enumerator.Current;
                    var message = GetMessageResponseFromUpdate(update);

                    if (message == null)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(message.Content))
                    {
                        context.Response.AddContent(message.Content);
                    }

                    if (message.Payload != null)
                    {
                        context.Response.Payload = message.Payload;
                    }

                    if (message.TotalTokens > 0)
                    {
                        context.Response.TotalTokens = message.TotalTokens;
                    }

                    context.Response.IsDone = message.IsDone;

                    await _pipeStream.WriteChunk(message, context.Id);

                    if (message.IsDone)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Debug.WriteLine("Streaming chat step was cancelled by the caller.");
                throw;
            }
            catch (OperationCanceledException) when (streamCts.IsCancellationRequested)
            {
                throw new TimeoutException("Streaming chat did not complete within the configured timeout.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"An error occurred during streaming chat: {ex.Message}");
                throw;
            }
            finally
            {
                if (enumerator != null)
                {
                    await enumerator.DisposeAsync();
                }

                _pipeStream.Complete(context.Id);
            }

            if (_next != null)
            {
                return await _next.ExecuteStepAsync(context, token);
            }

            return context;
        }

        private static MessageResponse? GetMessageResponseFromUpdate(StreamingChatMessageContent updates)
        {
            if (updates.InnerContent is StreamingChatCompletionUpdate openAiResponse)
            {
                var update = openAiResponse.ContentUpdate.LastOrDefault();
                var messageResponse = new MessageResponse();

                messageResponse.AddContent(update?.Text ?? string.Empty);

                if (update != null && update.Kind == ChatMessageContentPartKind.Image)
                {
                    messageResponse.Payload = new MessagePayload
                    {
                        Type = PayloadType.Image,
                        Data = update.ImageBytes?.ToArray() ?? Array.Empty<byte>(),
                        ContentType = "image/png",
                        Uri = update.ImageUri?.OriginalString ?? string.Empty
                    };
                }

                if (openAiResponse.Usage is not null)
                {
                    messageResponse.TotalTokens = openAiResponse.Usage.TotalTokenCount;
                }

                if (openAiResponse.FinishReason == ChatFinishReason.Stop)
                {
                    messageResponse.IsDone = true;
                }

                return messageResponse;
            }

            if (updates.InnerContent is ChatResponseStream ollamaUpdate)
            {
                var messageResponse = new MessageResponse();
                messageResponse.AddContent(ollamaUpdate.Message?.Content ?? string.Empty);

                if (ollamaUpdate.Message?.Images?.Any() == true)
                {
                    messageResponse.Payload = new MessagePayload
                    {
                        Type = PayloadType.Image,
                        ContentType = "image/png",
                        Uri = ollamaUpdate.Message.Images[0]
                    };
                }

                messageResponse.IsDone = ollamaUpdate.Done;
                return messageResponse;
            }

            return null;
        }
    }
}
