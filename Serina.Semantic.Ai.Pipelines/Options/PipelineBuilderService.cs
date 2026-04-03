using Microsoft.Extensions.DependencyInjection;
using Microsoft.SemanticKernel;
using Serina.Semantic.Ai.Pipelines.Interfaces;
using Serina.Semantic.Ai.Pipelines.SemanticKernel.ServiceSelectors;
using Serina.Semantic.Ai.Pipelines.Utils;
using System.Reflection;
using System.Text.Json;

namespace Serina.Semantic.Ai.Pipelines.Options
{
    public interface IPipelineBuilderService
    {
        IPipelineStep Build(string json, Dictionary<string, IEnumerable<KernelFunction>> mcpFunctions = null);
    }

    public sealed class PipelineBuilderService : IPipelineBuilderService
    {
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly IServiceProvider _serviceProvider;

        public PipelineBuilderService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public IPipelineStep Build(string json, Dictionary<string, IEnumerable<KernelFunction>> mcpFunctions = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(json);

            using var scope = _serviceProvider.CreateScope();

            var config = JsonSerializer.Deserialize<PipelineConfiguration>(json, SerializerOptions)
                ?? throw new ArgumentException("Invalid pipeline configuration JSON.", nameof(json));

            if (config.Config?.Steps == null || config.Config.Steps.Count == 0)
            {
                throw new InvalidOperationException("Pipeline configuration must contain at least one step.");
            }

            var builder = PipelineBuilder.New();

            foreach (var step in config.Config.Steps)
            {
                if (string.IsNullOrWhiteSpace(step.Type))
                {
                    throw new InvalidOperationException("Pipeline step type is required.");
                }

                var stepObj = ResolveFromDiByTypeName(scope.ServiceProvider, step.Type) as IPipelineStep
                    ?? throw new InvalidOperationException($"Resolved step '{step.Type}' does not implement {nameof(IPipelineStep)}.");

                builder.SetNext(stepObj);

                var kernelOptions = step.KernelOptions?.SemanticOptions
                    ?? throw new InvalidOperationException($"Kernel options are required for step '{step.Type}'.");

                builder.WithDefaultRetryHandler(kernelOptions);
                builder.WithKernel(kernelOptions, step.KernelOptions.UseRandom ? new RandomServiceSelector() : null);

                if (mcpFunctions != null)
                {
                    foreach (var func in mcpFunctions)
                    {
                        var functionName = func.Key.Replace("-", "_", StringComparison.Ordinal);
                        builder.GetKernelBuilder().Plugins.AddFromFunctions(functionName, func.Value);
                    }
                }

                if (step.KernelOptions.Plugins.Any())
                {
                    foreach (var pluginType in step.KernelOptions.Plugins)
                    {
                        var pluginInstance = ResolveFromDiByTypeName(scope.ServiceProvider, pluginType);
                        builder.WithPlugin(pluginInstance);
                    }
                }

                builder.AttachKernel();

                if (step.Filters.Any())
                {
                    foreach (var filter in step.Filters)
                    {
                        var filterObj = ResolveFromDiByTypeName(scope.ServiceProvider, filter.Type) as IMessageFilter
                            ?? throw new InvalidOperationException($"Resolved filter '{filter.Type}' does not implement {nameof(IMessageFilter)}.");

                        builder.AddFilter(filterObj);
                    }
                }

                if (step.Workers.Any())
                {
                    foreach (var worker in step.Workers)
                    {
                        var workerObj = ResolveFromDiByTypeName(scope.ServiceProvider, worker.Type) as ISerinaWorker
                            ?? throw new InvalidOperationException($"Resolved worker '{worker.Type}' does not implement {nameof(ISerinaWorker)}.");

                        builder.AddWorker(workerObj);
                    }
                }

                if (step.Reducers.Any())
                {
                    foreach (var reducer in step.Reducers)
                    {
                        var reducerObj = ResolveFromDiByTypeName(scope.ServiceProvider, reducer) as ISerinaReducer
                            ?? throw new InvalidOperationException($"Resolved reducer '{reducer}' does not implement {nameof(ISerinaReducer)}.");

                        builder.AddReducer(reducerObj);
                    }
                }

                if (step.Config != null)
                {
                    builder.AddConfig(step.Config);
                }
            }

            if (!string.IsNullOrWhiteSpace(config.Name))
            {
                builder.WithName(config.Name);
            }

            return builder.Build();
        }

        public static object ResolveFromDiByTypeName(IServiceProvider serviceProvider, string typeName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(typeName);

            var targetType = ResolveType(typeName);

            var service = serviceProvider.GetService(targetType);
            if (service != null)
            {
                return service;
            }

            if (targetType.IsInterface || targetType.IsAbstract)
            {
                var candidates = GetLoadableTypes()
                    .Where(t => !t.IsAbstract && targetType.IsAssignableFrom(t))
                    .ToList();

                foreach (var implementationType in candidates)
                {
                    var resolved = serviceProvider.GetService(implementationType);
                    if (resolved != null)
                    {
                        return resolved;
                    }
                }

                throw new InvalidOperationException($"No registered implementation found in DI for {typeName}.");
            }

            return ActivatorUtilities.CreateInstance(serviceProvider, targetType);
        }

        private static Type ResolveType(string typeName)
        {
            var directType = Type.GetType(typeName, throwOnError: false);
            if (directType != null)
            {
                return directType;
            }

            var targetType = GetLoadableTypes().FirstOrDefault(t =>
                string.Equals(t.FullName, typeName, StringComparison.Ordinal) ||
                string.Equals(t.Name, typeName, StringComparison.Ordinal));

            if (targetType != null)
            {
                return targetType;
            }

            throw new InvalidOperationException($"Type not found: {typeName}");
        }

        private static IEnumerable<Type> GetLoadableTypes()
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .SelectMany(assembly =>
                {
                    try
                    {
                        return assembly.GetTypes();
                    }
                    catch (ReflectionTypeLoadException exception)
                    {
                        return exception.Types.OfType<Type>();
                    }
                });
        }
    }
}
