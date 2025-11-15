using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Serina.Semantic.Ai.Pipelines.Utils;
using Serina.Semantic.Ai.Pipelines.ValueObject;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.SemanticKernel;
using Serina.Semantic.Ai.Pipelines.Steps;
using Serina.Semantic.Ai.Pipelines.SemanticKernel.Handlers;
using Serina.Semantic.Ai.Pipelines.SemanticKernel.ServiceSelectors;
using Serina.Semantic.Ai.Pipelines.Models;
using System.Text;

namespace Serina.Semantic.Ai.Pipelines.Filters;

/// <summary>
/// Chunk Filtering Strategy that summarizes large messages in chunks using Semantic Kernel.
/// </summary>
public sealed class ReduceAndChunkMessageFilter : IMessageFilter
{
    public int Threshold { get; set; } = 5000;
    public int ChunkSize { get; set; } = 4000;

    private readonly IOptions<SemanticKernelOptions> _semanticOptions;
    private readonly ILogger _logger;
    private readonly IOptions<SemanticKernelOptions> _modelOptions;

    public ReduceAndChunkMessageFilter(
        IOptions<SemanticKernelOptions> semanticOptions,
        IOptions<SemanticKernelOptions> modelOptions,
        ILogger<ReduceAndChunkMessageFilter> logger)
    {
        _semanticOptions = semanticOptions;
        _logger = logger;
        _modelOptions = modelOptions;
    }

    public async ValueTask<string> FilterAsync(string messageOrPath)
    {
        string text = File.Exists(messageOrPath)
            ? await File.ReadAllTextAsync(messageOrPath)
            : messageOrPath;

        int tokens = ApproximateTokenCount(text);
        if (tokens <= Threshold)
        {
            _logger.LogInformation("No summarization required for message filtering");
            return text;
        }

        _logger.LogWarning($"Message exceeds threshold ({tokens} tokens). Running chunked summarization.");

        var summaries = new List<string>();

        foreach (var chunk in ChunkText(text, ChunkSize))
        {
            var summary = await SummarizeAsync(chunk);
            if (!string.IsNullOrWhiteSpace(summary))
                summaries.Add(summary);
        }

        string combined = string.Join("\n\n", summaries);
        _logger.LogInformation($"Generated {summaries.Count} summaries. Running final condensation...");

        var finalSummary = await SummarizeAsync(combined);

        return finalSummary ?? combined;
    }

    private async Task<string?> SummarizeAsync(string text)
    {
        var pipeline = PipelineBuilder.New()
            .New(new DialogSummaryStep())
            .WithDelegateHandler(new SemanticKernelHandler(_modelOptions.Value!, new HttpClientHandler()))
            .WithKernel(new SemanticKernelOptions
            {
                Models = _semanticOptions.Value.Models.ToList()
            }, new RandomServiceSelector())
            .WithName("summary")
            .Build();

        var result = await pipeline.ExecuteStepAsync(new PipelineContext
        {
            RequestMessage = new RequestMessage(text, MessageRole.User, Guid.NewGuid())
        }, default);

        return result?.Response?.Content?.Trim();
    }

    private static IEnumerable<string> ChunkText(string text, int chunkSize)
    {
        for (int i = 0; i < text.Length; i += chunkSize)
        {
            yield return text.Substring(i, Math.Min(chunkSize, text.Length - i));
        }
    }

    private static int ApproximateTokenCount(string text) => text.Length / 4;
}
