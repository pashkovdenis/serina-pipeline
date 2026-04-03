using Microsoft.KernelMemory.DataFormats;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Serina.Semantic.Ai.Pipelines.Enumerations;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;
using Serina.Semantic.Ai.Pipelines.SemanticKernel;
using Serina.Semantic.Ai.Pipelines.ValueObject;

#pragma warning disable SKEXP0001
#pragma warning disable SKEXP0050
#pragma warning disable SKEXP0070

namespace Serina.Semantic.Ai.Pipelines.Steps
{
    public abstract class BaseStep
    {
        protected Kernel? _kernel;
        protected KernelPlugin? _prompts;
        protected readonly List<IMessageFilter> _filters = new();
        protected IPipelineStep? _next;
        protected int _limit;
        protected InferenceOptions? _inferenceOptions;
        protected readonly List<ISerinaReducer> _reducers = new();
        protected readonly List<ISerinaWorker> _workers = new();

        public virtual void AcceptKernel(Kernel kernel)
        {
            _kernel = kernel ?? throw new ArgumentNullException(nameof(kernel));
        }

        public virtual Kernel GetKernel() => _kernel ?? throw new InvalidOperationException("Kernel was not attached to the pipeline step.");

        public virtual void AddOptions(InferenceOptions options) => _inferenceOptions = options ?? throw new ArgumentNullException(nameof(options));

        public virtual void AddReducer(ISerinaReducer reducer)
        {
            ArgumentNullException.ThrowIfNull(reducer);
            _reducers.Add(reducer);
        }

        public virtual void AddMessageFilter(IMessageFilter filter)
        {
            ArgumentNullException.ThrowIfNull(filter);
            _filters.Add(filter);
        }

        public virtual ValueTask ConfigureAsync(Action<IPipelineStep> config)
        {
            return ValueTask.CompletedTask;
        }

        public virtual void Configure(object args)
        {
        }

        public void AddWorker(ISerinaWorker worker)
        {
            ArgumentNullException.ThrowIfNull(worker);
            _workers.Add(worker);
        }

        public virtual void SetLimitInSeconds(int limit)
        {
            _limit = limit * 1000;
        }

        public virtual void AddMessage(string message, MessageRole role, ChatHistory chatHistory)
        {
            ArgumentNullException.ThrowIfNull(chatHistory);

            switch (role)
            {
                case MessageRole.Bot:
                    chatHistory.AddAssistantMessage(message ?? string.Empty);
                    break;

                case MessageRole.User:
                    chatHistory.AddUserMessage(message ?? string.Empty);
                    break;

                case MessageRole.System:
                    chatHistory.AddSystemMessage(message ?? string.Empty);
                    break;
            }
        }

        public virtual async ValueTask<ChatHistory> ExecuteReduceAsync(
            PipelineContext context,
            ChatHistory original,
            IChatCompletionService chatService)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(original);
            ArgumentNullException.ThrowIfNull(chatService);

            var chatHistory = original;

            foreach (var reducer in _reducers)
            {
                chatHistory = await reducer.ReduceHistory(context, chatHistory, chatService) ?? chatHistory;
            }

            return chatHistory;
        }

        public RequestMessage[] ConvertToRequestMessages(ChatHistory chatHistory, Guid chatId)
        {
            ArgumentNullException.ThrowIfNull(chatHistory);

            return chatHistory
                .Select(m =>
                {
                    var role = m.Role.Label switch
                    {
                        "system" => MessageRole.System,
                        "user" => MessageRole.User,
                        "assistant" => MessageRole.Bot,
                        _ => MessageRole.User
                    };

                    return new RequestMessage(
                        m.Content ?? string.Empty,
                        role,
                        chatId);
                })
                .ToArray();
        }

        public virtual void SetNext(IPipelineStep step)
        {
            _next = step ?? throw new ArgumentNullException(nameof(step));
        }

        public virtual async ValueTask<PipelineContext> ExecuteStepAsync(PipelineContext context, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(context);

            var request = context.RequestMessage ?? throw new InvalidOperationException("Pipeline context must contain a request message.");

            if (_limit > 0)
            {
                await Task.Delay(_limit, token);
            }

            if (_filters.Any())
            {
                if (!string.IsNullOrWhiteSpace(request.Content))
                {
                    foreach (var filter in _filters)
                    {
                        request = request.WithContent(await filter.FilterAsync(request.Content));
                    }
                }
                else if (request.History is { Length: > 0 })
                {
                    foreach (var filter in _filters)
                    {
                        var updatedHistory = new List<RequestMessage>(request.History.Length);

                        foreach (var msg in request.History)
                        {
                            if (msg.Role == MessageRole.User)
                            {
                                var filtered = await filter.FilterAsync(msg.Content);
                                updatedHistory.Add(msg.WithContent(filtered));
                            }
                            else
                            {
                                updatedHistory.Add(msg);
                            }
                        }

                        request = request with { History = updatedHistory.ToArray() };
                    }
                }

                context.RequestMessage = request;
            }

            foreach (var worker in _workers)
            {
                await worker.TickAsync(context);
            }

            return context;
        }

        public virtual ValueTask PrepareHistoryAsync(PipelineContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            var request = context.RequestMessage ?? throw new InvalidOperationException("Pipeline context must contain a request message.");
            context.ChatHistory = new ChatHistory();

            if (request.History != null && request.History.Any())
            {
                AddMessage(context, context.ChatHistory);
            }
            else
            {
                AddMessage(request.Content ?? string.Empty, MessageRole.User, request.Payload, context.ChatHistory);
            }

            return ValueTask.CompletedTask;
        }

        private void AddMessage(PipelineContext context, ChatHistory chatHistory)
        {
            foreach (var message in context.RequestMessage.History ?? Array.Empty<RequestMessage>())
            {
                AddMessage(message.Content, message.Role, message.Payload, chatHistory);
            }
        }

        private void AddMessage(string message, MessageRole role, MessagePayload? payload = null, ChatHistory? chatHistory = null)
        {
            ArgumentNullException.ThrowIfNull(chatHistory);

            var content = message ?? string.Empty;

            switch (role)
            {
                case MessageRole.Bot:
                    chatHistory.AddAssistantMessage(content);
                    break;

                case MessageRole.User:
                    if (payload?.Type == PayloadType.File && !string.IsNullOrWhiteSpace(payload.Uri))
                    {
                        content += $"\n\n[File attached: {payload.Uri}]";
                    }

                    var userMessage = new ChatMessageContentItemCollection { new TextContent(content) };

                    if (payload?.Type == PayloadType.Image && !string.IsNullOrWhiteSpace(payload.Uri))
                    {
                        userMessage.Add(new ImageContent(payload.Uri));
                    }

                    chatHistory.AddUserMessage(userMessage);
                    break;

                case MessageRole.System:
                    chatHistory.AddSystemMessage(content);
                    break;
            }
        }
    }
}
