using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Agents;
using Microsoft.SemanticKernel.Agents.Chat;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.AzureOpenAI;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using OllamaSharp.Models.Chat;
using OpenAI.Chat;
using Serina.Semantic.Ai.Pipelines.Enumerations;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;
using Serina.Semantic.Ai.Pipelines.Steps;

#pragma warning disable SKEXP0001
#pragma warning disable SKEXP0050
#pragma warning disable SKEXP0070
#pragma warning disable SKEXP0110

namespace Serina.Semantic.Ai.Pipelines.Steps.Chat
{
    public sealed class AgentStreamingChat : BaseStep, IPipelineStep
    {
        private readonly IPipelineStream _pipeStream;

        private AgentGroupChat? _chat;
        private bool _resetOnInput;

        public AgentStreamingChat(IPipelineStream pipeStream)
        {
            _pipeStream = pipeStream;
        }

        public override async ValueTask<PipelineContext> ExecuteStepAsync(PipelineContext context, CancellationToken token)
        {
            context = await base.ExecuteStepAsync(context, token);
            var request = context.RequestMessage ?? throw new InvalidOperationException("Pipeline context must contain a request message.");

            if (_chat == null)
            {
                throw new InvalidOperationException("Chat is not configured.");
            }

            if (_resetOnInput)
            {
                await _chat.ResetAsync();
            }

            _chat.AddChatMessage(new Microsoft.SemanticKernel.ChatMessageContent(AuthorRole.User, request.Content ?? string.Empty));

            context.Response = new MessageResponse();
            var closed = false;

            try
            {
                await foreach (var chatUpdate in _chat.InvokeStreamingAsync())
                {
                    var messageResponse = GetMessageResponseFromUpdate(chatUpdate);
                    if (messageResponse == null)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(messageResponse.Content))
                    {
                        context.Response.AddContent(messageResponse.Content);
                    }

                    if (messageResponse.Payload != null)
                    {
                        context.Response.Payload = messageResponse.Payload;
                    }

                    if (messageResponse.TotalTokens > 0)
                    {
                        context.Response.TotalTokens = messageResponse.TotalTokens;
                    }

                    context.Response.IsDone = messageResponse.IsDone;

                    await _pipeStream.WriteChunk(messageResponse, context.Id);

                    if (messageResponse.IsDone)
                    {
                        _pipeStream.Complete(context.Id);
                        closed = true;
                        break;
                    }
                }
            }
            finally
            {
                if (!closed)
                {
                    _pipeStream.Complete(context.Id);
                }
            }

            if (_next != null)
            {
                return await _next.ExecuteStepAsync(context, token);
            }

            return context;
        }

        public override void Configure(object args)
        {
            if (args is not AgentChatConfiguration cfg)
            {
                throw new InvalidOperationException("AgentChatConfiguration expected.");
            }

            cfg.Validate();

            _resetOnInput = cfg.ResetOnInput;

            var kernel = GetKernel();
            var agents = new List<ChatCompletionAgent>();

            foreach (var definition in cfg.AgentDefinition)
            {
                var agent = new ChatCompletionAgent
                {
                    Name = definition.Key,
                    Instructions = definition.Value,
                    Kernel = kernel.Clone(),
                    Arguments = new KernelArguments(new AzureOpenAIPromptExecutionSettings
                    {
                        ToolCallBehavior = ToolCallBehavior.AutoInvokeKernelFunctions,
                        FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(options: new FunctionChoiceBehaviorOptions
                        {
                            AllowConcurrentInvocation = true,
                            AllowParallelCalls = true
                        }),
                    })
                };

                agents.Add(agent);
            }

            if (agents.Count == 1)
            {
                _chat = new AgentGroupChat([.. agents]);
                return;
            }

            const string terminationToken = "yes";
            var historyReducer = new ChatHistoryTruncationReducer(cfg.HistoryReducerLimit);

            _chat = new AgentGroupChat([.. agents])
            {
                ExecutionSettings = new AgentGroupChatSettings
                {
                    SelectionStrategy = new KernelFunctionSelectionStrategy(cfg.StrategySelectionFunction, kernel)
                    {
                        InitialAgent = agents.First(),
                        HistoryReducer = historyReducer,
                        HistoryVariableName = "lastmessage",
                        ResultParser = result => result.GetValue<string>() ?? agents.First().Name ?? string.Empty
                    },
                    TerminationStrategy = new KernelFunctionTerminationStrategy(cfg.TerminationFunction, kernel)
                    {
                        Agents = [agents.Last()],
                        HistoryReducer = historyReducer,
                        HistoryVariableName = "lastmessage",
                        MaximumIterations = 12,
                        ResultParser = result => result.GetValue<string>()?.Contains(terminationToken, StringComparison.OrdinalIgnoreCase) ?? false
                    }
                }
            };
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

        public sealed class AgentChatConfiguration
        {
            public Dictionary<string, string> AgentDefinition { get; set; } = new();

            public int HistoryReducerLimit { get; set; } = 1;

            public KernelFunction TerminationFunction { get; set; } = default!;

            public KernelFunction StrategySelectionFunction { get; set; } = default!;

            public bool ResetOnInput { get; set; }

            public void Validate()
            {
                if (AgentDefinition == null || AgentDefinition.Count == 0)
                {
                    throw new InvalidOperationException("Agent definition empty.");
                }

                if (AgentDefinition.Count > 1 && (TerminationFunction == default || StrategySelectionFunction == default))
                {
                    throw new InvalidOperationException("Termination and Strategy functions are required.");
                }
            }
        }
    }
}
