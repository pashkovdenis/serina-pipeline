using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using OllamaSharp.Models.Chat;
using OpenAI.Chat;
using Serina.Semantic.Ai.Pipelines.Enumerations;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;
using Serina.Semantic.Ai.Pipelines.ValueObject;
using System.Diagnostics;
using System.Net.Mime;
using System.Threading.Tasks;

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

            await base.PrepareHistoryAsync(context);

            await base.ExecuteStepAsync(context, token);

          
            

            var chatService = _kernel.GetRequiredService<IChatCompletionService>();


            // create inference options 
            OpenAIPromptExecutionSettings openAIPromptExecutionSettings = _inferenceOptions?.ToExecutionSettings() ?? new()
            {
                ToolCallBehavior = context.EnableFunctions ? ToolCallBehavior.AutoInvokeKernelFunctions : null,
                Temperature = context.RequestMessage.Temperature,
                ModelId = context.RequestMessage.model ?? null,
                FunctionChoiceBehavior = context.AutoFunction ? FunctionChoiceBehavior.Auto(options: new FunctionChoiceBehaviorOptions
                {
                    AllowConcurrentInvocation = true,
                    AllowParallelCalls = true
                }) : null,

               
            };
             
            context.ChatHistory = await ExecuteReduceAsync(context, context.ChatHistory, _kernel.GetRequiredService<IChatCompletionService>()); 

            // Replace if was summarized 
            if (context.RequestMessage.History != null && context.RequestMessage.History.Length > context.ChatHistory.Count)
            {
                var history = ConvertToRequestMessages(context.ChatHistory, context.RequestMessage.ChatId);

                context.RequestMessage = context.RequestMessage with
                {
                    History = history
                };

                context.ChatHistory = new ChatHistory();
                await base.PrepareHistoryAsync(context);
            } 


            using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            streamCts.CancelAfter(TimeSpan.FromSeconds(60));

            IAsyncEnumerator<StreamingChatMessageContent>? enumerator = null;

            try
            {
                var stream = chatService.GetStreamingChatMessageContentsAsync(
                    context.ChatHistory,
                    openAIPromptExecutionSettings,
                    kernel: _kernel);

                enumerator = stream.GetAsyncEnumerator(token);

                while (await enumerator.MoveNextAsync())
                {
                    var update = enumerator.Current;
                    var msg = GetMessageResponseFromUpdate(update);

                    if (msg != null)
                        await _pipeStream.WriteChunk(msg, context.Id);

                    if (msg?.IsDone == true)
                        break;
                }
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == token)
            {
                Debug.WriteLine("Streaming chat step was cancelled by the caller.");
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"An error occurred during streaming chat: {ex.Message}");
                throw;
            }
            finally
            {
                if (enumerator != null)
                    await enumerator.DisposeAsync();

                _pipeStream.Complete(context.Id);
            }



            if (_next != null)
            {
                return await _next.ExecuteStepAsync(context, token);
            }


            return context;
        }


        private MessageResponse GetMessageResponseFromUpdate(StreamingChatMessageContent updates)
        {
            if (updates.InnerContent is StreamingChatCompletionUpdate openAiResponse)
            {

                var update = openAiResponse.ContentUpdate.LastOrDefault();

                var messageResponse = new MessageResponse();

                messageResponse.AddContent(update?.Text ?? "");

                if (update != null && update.Kind == ChatMessageContentPartKind.Image)
                {
                    messageResponse.Payload = new MessagePayload
                    {
                        Type = PayloadType.Image,
                        Data = update.ImageBytes.ToArray(),
                        ContentType = "image/png",
                        Uri = update.ImageUri.OriginalString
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

                messageResponse.AddContent(ollamaUpdate?.Message?.Content ?? "");

                if (ollamaUpdate?.Message?.Images != default)
                {
                    messageResponse.Payload = new MessagePayload
                    {
                        Type = PayloadType.Image,
                        // Data = update.ImageBytes.ToArray(),
                        ContentType = "image/png",
                        Uri = ollamaUpdate?.Message?.Images[0]
                    };
                }

                messageResponse.IsDone = ollamaUpdate.Done;
                return messageResponse;
            }



            return default;
        }


    

    }
}
