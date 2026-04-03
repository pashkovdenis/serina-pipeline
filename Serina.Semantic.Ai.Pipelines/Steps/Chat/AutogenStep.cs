using AutoGen.Core;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.Models;

namespace Serina.Semantic.Ai.Pipelines.Steps.Chat
{
    public sealed class AutogenStep : BaseStep, IPipelineStep
    {
        private GroupChat? _chat;
        private readonly IPipelineStream _pipeStream;
        private string _terminationCode = string.Empty;
        private int _maxRound = 10;

        public AutogenStep(IPipelineStream pipeStream)
        {
            _pipeStream = pipeStream;
        }

        public override async ValueTask<PipelineContext> ExecuteStepAsync(PipelineContext context, CancellationToken token)
        {
            await base.ExecuteStepAsync(context, token);
            var request = context.RequestMessage ?? throw new InvalidOperationException("Pipeline context must contain a request message.");

            if (_chat == null)
            {
                throw new InvalidOperationException("Autogen group chat is not configured.");
            }

            var taskMessage = new MessageEnvelope<ChatMessageContent>(
                new ChatMessageContent(AuthorRole.User, request.Content ?? string.Empty),
                from: "User");

            context.Response = new MessageResponse();
            var closed = false;

            await foreach (var message in _chat.SendAsync([taskMessage], maxRound: _maxRound))
            {
                var content = (message switch
                {
                    MessageEnvelope<ChatMessageContent> envelope => envelope.Content.ToString(),
                    TextMessage textMessage => textMessage.GetContent(),
                    _ => string.Empty
                }) ?? string.Empty;

                var part = new MessageResponse();
                part.AddContent(content ?? string.Empty);

                if (!string.IsNullOrEmpty(content))
                {
                    context.Response.AddContent(content);
                }

                await _pipeStream.WriteChunk(part, context.Id);

                if (!string.IsNullOrWhiteSpace(_terminationCode) &&
                    content.Contains(_terminationCode, StringComparison.OrdinalIgnoreCase))
                {
                    _pipeStream.Complete(context.Id);
                    closed = true;
                    break;
                }
            }

            if (!closed)
            {
                _pipeStream.Complete(context.Id);
            }

            if (_next != null)
            {
                return await _next.ExecuteStepAsync(context, token);
            }

            return context;
        }

        public override void Configure(object args)
        {
            if (args is not AutogenGroupChatConfig cfg)
            {
                throw new InvalidOperationException("AutogenGroupChatConfig expected.");
            }

            _chat = cfg.Chat ?? throw new InvalidOperationException("Group chat is required.");
            _terminationCode = cfg.TerminationCode ?? string.Empty;
            _maxRound = cfg.MaxRound;
        }

        public sealed class AutogenGroupChatConfig
        {
            public GroupChat Chat { get; set; } = default!;

            public string TerminationCode { get; set; } = string.Empty;

            public int MaxRound { get; set; } = 10;
        }
    }
}
