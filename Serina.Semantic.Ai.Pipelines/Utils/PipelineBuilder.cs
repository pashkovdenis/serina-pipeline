using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.KernelMemory;
using Microsoft.KernelMemory.AI;
using Microsoft.KernelMemory.AI.Ollama;
using Microsoft.KernelMemory.Configuration;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Embeddings;
using Microsoft.SemanticKernel.Memory;
using Microsoft.SemanticKernel.Plugins.Memory;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.SemanticKernel;
using Serina.Semantic.Ai.Pipelines.SemanticKernel.Cache;
using Serina.Semantic.Ai.Pipelines.SemanticKernel.Handlers;

#pragma warning disable SKEXP0001
#pragma warning disable SKEXP0050
#pragma warning disable SKEXP0070
#pragma warning disable SKEXP0020

namespace Serina.Semantic.Ai.Pipelines.Utils
{
    public sealed class PipelineBuilder
    {
        private const int MaxTimeoutInSeconds = 600;

        private IPipelineStep? _currentStep;
        private IPipelineStep? _initialStep;
        private IKernelBuilder? _kernelBuilder;
        private DelegatingHandler? _delegateHandler;
        private int _limit;
        private string? _name;
        private object? _config;
        private bool _configApplied;

        public static PipelineBuilder New() => new PipelineBuilder();

        public bool _useLocalTextStore { get; set; }

        public Kernel? KernelObject { get; private set; }

        public PipelineBuilder New(IPipelineStep step)
        {
            ArgumentNullException.ThrowIfNull(step);

            _currentStep = step;
            _initialStep = step;

            ApplyPendingLimit(step);
            return this;
        }

        public PipelineBuilder WithName(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            _name = name;
            return this;
        }

        public IKernelBuilder GetKernelBuilder()
        {
            return _kernelBuilder ?? throw new InvalidOperationException("Kernel is not added.");
        }

        public PipelineBuilder WithKernel(SemanticKernelOptions kernelOptions, IAIServiceSelector serviceSelector = null)
        {
            ArgumentNullException.ThrowIfNull(kernelOptions);

            if (kernelOptions.Models == null || kernelOptions.Models.Count == 0)
            {
                throw new InvalidOperationException("At least one semantic model must be configured.");
            }

            var builder = Kernel.CreateBuilder();

            foreach (var model in kernelOptions.Models)
            {
                AddChatCompletionByType(
                    model.Endpoint,
                    model.Name,
                    model.Key,
                    (EngineType)model.EngineType,
                    builder);
            }

            if (serviceSelector != null)
            {
                builder.Services.AddSingleton(serviceSelector);
            }

            _kernelBuilder = builder;
            return this;
        }

        public PipelineBuilder WithDelegateHandler(DelegatingHandler handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            _delegateHandler = handler;
            return this;
        }

        public PipelineBuilder AddOllamaChatCompletion(string endpoint, string model)
        {
            GetKernelBuilder().AddOllamaChatCompletion(model, new Uri(endpoint));
            return this;
        }

        public PipelineBuilder AddWorker(ISerinaWorker worker)
        {
            ArgumentNullException.ThrowIfNull(worker);
            EnsureStepConfigured().AddWorker(worker);
            return this;
        }

        public PipelineBuilder WithModelSelectStrategy(IAIServiceSelector serviceSelector)
        {
            ArgumentNullException.ThrowIfNull(serviceSelector);
            GetKernelBuilder().Services.AddSingleton(serviceSelector);
            return this;
        }

        public PipelineBuilder SetNext(IPipelineStep step)
        {
            ArgumentNullException.ThrowIfNull(step);

            if (_currentStep == null)
            {
                _currentStep = step;
                _initialStep = step;
                ApplyPendingLimit(step);
                return this;
            }

            _currentStep.SetNext(step);
            _currentStep = step;
            ApplyPendingLimit(step);
            return this;
        }

        public PipelineBuilder WithLimit(int limit)
        {
            _limit = limit;

            if (_currentStep != null)
            {
                _currentStep.SetLimitInSeconds(_limit);
            }

            return this;
        }

        public PipelineBuilder AddFilter(IMessageFilter filter)
        {
            ArgumentNullException.ThrowIfNull(filter);
            EnsureStepConfigured().AddMessageFilter(filter);
            return this;
        }

        public PipelineBuilder UseLocalTextStore()
        {
            _useLocalTextStore = true;
            return this;
        }

        public PipelineBuilder AttachKernel(Kernel existingKernel = null)
        {
            var step = EnsureStepConfigured();
            var kernel = existingKernel == null ? BuildKernel() : existingKernel.Clone();

            step.AcceptKernel(kernel);
            KernelObject = kernel;
            ApplyPendingConfigIfPossible(force: true);

            return this;
        }

        public Kernel GetKernel()
        {
            return BuildKernel();
        }

        public IPipelineStep Build()
        {
            ApplyPendingConfigIfPossible(force: KernelObject != null);

            if (_initialStep == null)
            {
                throw new InvalidOperationException("Pipeline contains no steps.");
            }

            if (!string.IsNullOrWhiteSpace(_name))
            {
                PipelineRegistry.Add(_name, _initialStep);
            }

            return _initialStep;
        }

        public PipelineBuilder WithCache(string endpoint, string embedingModel)
        {
            var builder = GetKernelBuilder();

            builder.AddOllamaTextEmbeddingGeneration(embedingModel, new Uri(endpoint));
            builder.Services.AddSingleton<IMemoryStore>(_ => new VolatileMemoryStore());
            builder.Services.AddSingleton<ISemanticTextMemory, SemanticTextMemory>();
            builder.Services.AddSingleton<IPromptRenderFilter, PromptCacheFilter>();
            builder.Services.AddSingleton<IFunctionInvocationFilter, FunctionCacheFilter>();

            return this;
        }

        public PipelineBuilder WithRedisCache(string endpoint, string embedingModel)
        {
            var builder = GetKernelBuilder();

            builder.AddOllamaTextEmbeddingGeneration(embedingModel, new Uri(endpoint));
            builder.Services.AddSingleton<ISemanticTextMemory, SemanticTextMemory>();
            builder.Services.AddSingleton<IPromptRenderFilter, PromptCacheFilter>();
            builder.Services.AddSingleton<IFunctionInvocationFilter, FunctionCacheFilter>();

            return this;
        }

        public PipelineBuilder WithPlugin(object plugin, string name = null)
        {
            ArgumentNullException.ThrowIfNull(plugin);
            GetKernelBuilder().Plugins.AddFromObject(plugin, name);
            return this;
        }

        public PipelineBuilder WithDefaultRetryHandler(SemanticKernelOptions opts)
        {
            WithDelegateHandler(new SemanticKernelHandler(new HttpClientHandler()));
            return this;
        }

        public PipelineBuilder AddReducer(ISerinaReducer reducer)
        {
            ArgumentNullException.ThrowIfNull(reducer);
            EnsureStepConfigured().AddReducer(reducer);
            return this;
        }

        public PipelineBuilder AddOptions(InferenceOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            EnsureStepConfigured().AddOptions(options);
            return this;
        }

        public PipelineBuilder AddConfig(object cfg)
        {
            _config = cfg ?? throw new ArgumentNullException(nameof(cfg));
            _configApplied = false;
            ApplyPendingConfigIfPossible(force: KernelObject != null);
            return this;
        }

        public PipelineBuilder WithKernelMemoryOllama(string textModel, string embedingModel, string endPoint, TagCollection tags = null, string qdrantHost = null)
        {
            var config = new OllamaConfig
            {
                Endpoint = endPoint,
                TextModel = new OllamaModelConfig(textModel, 5000),
                EmbeddingModel = new OllamaModelConfig(embedingModel, 2048),
            };

            var memoryBuilder = new KernelMemoryBuilder()
                .WithOllamaTextGeneration(config, new CL100KTokenizer())
                .WithOllamaTextEmbeddingGeneration(config, new CL100KTokenizer())
                .Configure(builder => builder.Services.AddLogging(l =>
                {
                    l.AddDebug();
                    l.AddConsole();
                }));

            if (!string.IsNullOrWhiteSpace(qdrantHost))
            {
                memoryBuilder.WithQdrantMemoryDb(new QdrantConfig
                {
                    Endpoint = qdrantHost
                });
            }

            var memory = memoryBuilder.Build();
            var plugin = new MemoryPlugin(memory, waitForIngestionToComplete: true, defaultIngestionTags: tags, defaultRetrievalTags: tags);
            var registerName = !string.IsNullOrWhiteSpace(_name) ? _name : endPoint;

            if (!MemoryRegister.Exists(registerName))
            {
                MemoryRegister.Add(registerName, memory);
            }
            else
            {
                MemoryRegister.Add(registerName, memory);
            }

            return WithPlugin(plugin, "memory");
        }

        public PipelineBuilder WithKernelMemoryAzure(string textModel, string embedingModel, string endPoint, string key,
            TagCollection tags = null, string qdrantHost = null)
        {
            var azureConfigEmbeding = new AzureOpenAIConfig
            {
                Endpoint = endPoint,
                APIKey = key,
                Deployment = embedingModel,
                Auth = AzureOpenAIConfig.AuthTypes.APIKey,
                APIType = AzureOpenAIConfig.APITypes.EmbeddingGeneration,
            };

            var azureConfigText = new AzureOpenAIConfig
            {
                Endpoint = endPoint,
                APIKey = key,
                Deployment = textModel,
                Auth = AzureOpenAIConfig.AuthTypes.APIKey,
                APIType = AzureOpenAIConfig.APITypes.TextCompletion,
            };

            var memoryBuilder = new KernelMemoryBuilder()
                .WithAzureOpenAITextGeneration(azureConfigText)
                .WithAzureOpenAITextEmbeddingGeneration(azureConfigEmbeding)
                .WithCustomTextPartitioningOptions(new TextPartitioningOptions
                {
                    MaxTokensPerParagraph = 1000,
                    OverlappingTokens = 50
                })
                .Configure(builder => builder.Services.AddLogging(l =>
                {
                    l.AddDebug();
                    l.AddConsole();
                }));

            if (!string.IsNullOrWhiteSpace(qdrantHost))
            {
                memoryBuilder.WithQdrantMemoryDb(new QdrantConfig
                {
                    Endpoint = qdrantHost
                });
            }

            var memory = memoryBuilder.Build();
            var plugin = new MemoryPlugin(
                memory,
                waitForIngestionToComplete: true,
                defaultIngestionTags: tags,
                defaultRetrievalTags: tags);

            var registerName = !string.IsNullOrWhiteSpace(_name) ? _name : endPoint;
            MemoryRegister.Add(registerName, memory);

            return WithPlugin(plugin, "memory");
        }

        public PipelineBuilder WithKernelOpenAi(string model, string key)
        {
            var builder = Kernel.CreateBuilder();
            builder.AddOpenAIChatCompletion(model, key, serviceId: model);
            _kernelBuilder = builder;
            return this;
        }

        private void AddChatCompletionByType(string endpoint, string model, string key, EngineType type, IKernelBuilder builder)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);

            switch (type)
            {
                case EngineType.OpenAi:
                    builder.AddOpenAIChatCompletion(
                        model,
                        key,
                        serviceId: model,
                        httpClient: _delegateHandler != null ? CreateHttpClient() : null);
                    break;

                case EngineType.Azure:
                    builder.AddAzureOpenAIChatCompletion(
                        model,
                        endpoint,
                        key,
                        httpClient: _delegateHandler != null ? CreateHttpClient() : null);
                    break;

                default:
                    builder.AddOllamaChatCompletion(
                        model,
                        httpClient: CreateHttpClient(endpoint),
                        serviceId: model);
                    break;
            }
        }

        private Kernel BuildKernel()
        {
            var kernel = GetKernelBuilder().Build();

            if (_useLocalTextStore)
            {
                var memoryStore = new VolatileMemoryStore();
                var embeddingService = kernel.GetRequiredService<ITextEmbeddingGenerationService>();
                var semanticTextMemory = new SemanticTextMemory(memoryStore, embeddingService);
                kernel.ImportPluginFromObject(new TextMemoryPlugin(semanticTextMemory));
            }

            return kernel;
        }

        private HttpClient CreateHttpClient(string endpoint = null)
        {
            if (_delegateHandler != null)
            {
                var client = new HttpClient(_delegateHandler, disposeHandler: false)
                {
                    Timeout = TimeSpan.FromSeconds(MaxTimeoutInSeconds)
                };

                if (!string.IsNullOrWhiteSpace(endpoint))
                {
                    client.BaseAddress = new Uri(endpoint);
                }

                return client;
            }

            var defaultClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(MaxTimeoutInSeconds)
            };

            if (!string.IsNullOrWhiteSpace(endpoint))
            {
                defaultClient.BaseAddress = new Uri(endpoint);
            }

            return defaultClient;
        }

        private IPipelineStep EnsureStepConfigured()
        {
            return _currentStep ?? throw new InvalidOperationException("Pipeline step is not configured.");
        }

        private void ApplyPendingLimit(IPipelineStep step)
        {
            if (_limit > 0)
            {
                step.SetLimitInSeconds(_limit);
            }
        }

        private void ApplyPendingConfigIfPossible(bool force)
        {
            if (_configApplied || _config == null || _currentStep == null)
            {
                return;
            }

            if (!force && KernelObject == null)
            {
                return;
            }

            _currentStep.Configure(_config);
            _configApplied = true;
        }
    }
}
