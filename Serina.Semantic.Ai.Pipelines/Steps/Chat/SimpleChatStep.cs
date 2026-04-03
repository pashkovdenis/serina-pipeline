using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;
using Serina.Semantic.Ai.Pipelines.Steps;

#pragma warning disable SKEXP0001
#pragma warning disable SKEXP0050
#pragma warning disable SKEXP0070

namespace Serina.Semantic.Ai.Pipelines.Steps.Chat
{
    public sealed class SimpleChatStep : BaseStep, IPipelineStep
    {
        public override async ValueTask<PipelineContext> ExecuteStepAsync(PipelineContext context, CancellationToken token)
        {
            var kernel = GetKernel();
            var chatService = kernel.GetRequiredService<IChatCompletionService>();

            await PrepareHistoryAsync(context);
            await base.ExecuteStepAsync(context, token);

            var executionSettings = _inferenceOptions?.ToExecutionSettings() ?? new OpenAIPromptExecutionSettings();
            executionSettings.ToolCallBehavior = context.EnableFunctions ? ToolCallBehavior.AutoInvokeKernelFunctions : executionSettings.ToolCallBehavior;
            executionSettings.Temperature = context.RequestMessage.Temperature;
            executionSettings.FunctionChoiceBehavior = context.AutoFunction
                ? FunctionChoiceBehavior.Auto(options: new FunctionChoiceBehaviorOptions
                {
                    AllowConcurrentInvocation = true,
                    AllowParallelCalls = true
                })
                : executionSettings.FunctionChoiceBehavior;
            executionSettings.ModelId = context.RequestMessage.model ?? executionSettings.ModelId;

            context.ChatHistory = await ExecuteReduceAsync(context, context.ChatHistory, chatService);

            if (context.RequestMessage.History != null && context.RequestMessage.History.Length > context.ChatHistory.Count)
            {
                context.RequestMessage = context.RequestMessage with
                {
                    History = ConvertToRequestMessages(context.ChatHistory, context.RequestMessage.ChatId)
                };
            }

            var message = await chatService.GetChatMessageContentAsync(context.ChatHistory, executionSettings, kernel: kernel);

            context.Response = new MessageResponse();
            context.Response.AddContent(message.Content ?? message.ToString());

            if (_next != null)
            {
                return await _next.ExecuteStepAsync(context, token);
            }

            return context;
        }
    }
}
