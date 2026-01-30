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
        protected Kernel _kernel;
        protected KernelPlugin _prompts;
        protected List<IMessageFilter> _filters = new List<IMessageFilter>();
        protected IPipelineStep _next;
        protected int _limit;

        protected InferenceOptions _inferenceOptions;

        protected List<ISerinaReducer> _reducers = new List<ISerinaReducer>();
        protected List<ISerinaWorker> _workers = new List<ISerinaWorker>();

        public virtual void AcceptKernel(Kernel kernel)
        {
            _kernel = kernel;
        }

        public virtual Kernel GetKernel() => _kernel;

        public virtual void AddOptions(InferenceOptions options) => _inferenceOptions = options;

        public virtual void AddReducer(ISerinaReducer reducer) => _reducers.Add(reducer);

        public virtual void AddMessageFilter(IMessageFilter filter) => _filters.Add(filter);

        public virtual ValueTask ConfigureAsync(Action<IPipelineStep> config)
        {
            return ValueTask.CompletedTask;
        }

        public virtual void Configure(object args)
        {
        }

        public void AddWorker(ISerinaWorker worker) => _workers.Add(worker);

        public virtual void SetLimitInSeconds(int limit)
        {
            _limit = limit * 1000;
        }

        public virtual void AddMessage(string message, MessageRole role, ChatHistory chatHistory)
        {
            if (role == MessageRole.Bot)
                chatHistory.AddAssistantMessage(message);

            if (role == MessageRole.User)
                chatHistory.AddUserMessage(message);

            if (role == MessageRole.System)
                chatHistory.AddSystemMessage(message);
        }

        public virtual async ValueTask<ChatHistory> ExecuteReduceAsync(
            PipelineContext context, 
            ChatHistory original, 
            IChatCompletionService chatService)
        {
            ChatHistory chatHistory = null;
    

            // Execute reducers 
            if (_reducers.Any())
            {
                foreach (var reducer in _reducers)
                {
                    chatHistory = await reducer.ReduceHistory(context, chatHistory ?? original, chatService);
                }
            }




            return chatHistory ?? original;
        }

        public RequestMessage[] ConvertToRequestMessages(
        ChatHistory chatHistory,
        Guid chatId)
            {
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

        public virtual void SetNext(IPipelineStep step) => _next = step;

        public virtual async ValueTask<PipelineContext> ExecuteStepAsync(PipelineContext context, CancellationToken token)
        {
            if (_limit > 0)
                await Task.Delay(_limit, token);

            if (!_filters.Any())
                return context;

            foreach (var filter in _filters)
            {
                var request = context.RequestMessage;

                if (!string.IsNullOrWhiteSpace(request.Content))
                {
                    var filtered = await filter.FilterAsync(request.Content);
                    context.RequestMessage = request.WithContent(filtered);
                }
                else if (request.History is { Length: > 0 })
                {
                    var updatedHistory = new List<RequestMessage>();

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

                    context.RequestMessage = request with { History = updatedHistory.ToArray() };
                }
            }

            if (_workers.Any())
            {
                foreach (var worker in _workers)
                {
                    await worker.TickAsync(context);
                }

            }

            return context;
        }


        /// <summary>
        /// Prepare ChatHistory 
        /// </summary>
        /// <param name="context"></param>
        /// <returns></returns>
        public virtual async ValueTask PrepareHistoryAsync(PipelineContext context)
        {

            context.ChatHistory = new ChatHistory();

            if (context.RequestMessage.History != null && context.RequestMessage.History.Any())
            {
                AddMessage(context, context.ChatHistory); 
            
            } else
            {

                AddMessage(context.RequestMessage.Content, MessageRole.User, context.ChatHistory);

            }

        }

        private void AddMessage(PipelineContext context, ChatHistory chatHistory)
        {
            foreach (var h in context.RequestMessage.History)
            {
                AddMessage(h.Content, h.Role, h.Payload, chatHistory);
            }
        }

        private void AddMessage(string message, MessageRole role, MessagePayload payload = null, ChatHistory chatHistory = null)
        {
            switch (role)
            {
                case MessageRole.Bot:
                    chatHistory.AddAssistantMessage(message);
                    break;

                case MessageRole.User:

                    if (payload?.Type == PayloadType.File)
                    {
                        message += $"\n\n[File attached: {payload.Uri}]";   
                    }

                    var userMessage = new ChatMessageContentItemCollection { new TextContent(message ) };

                    if (payload?.Type == PayloadType.Image)
                        userMessage.Add(new ImageContent(payload.Uri));
 

                    chatHistory.AddUserMessage(userMessage);
                    break;

                case MessageRole.System:
                    chatHistory.AddSystemMessage(message);
                    break;
            }
        }

    }
}
