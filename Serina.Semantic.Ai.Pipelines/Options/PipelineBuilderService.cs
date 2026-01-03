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
        private readonly IServiceProvider _serviceProvider;

        public PipelineBuilderService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        /// <summary>
        /// Build from JSON configuration
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        /// <exception cref="ArgumentException"></exception>
        public IPipelineStep Build(string json, Dictionary<string, IEnumerable<KernelFunction>> mcpFunctions = null)
        {
            using var scope = _serviceProvider.CreateScope();

            var config = JsonSerializer.Deserialize<PipelineConfiguration>(json);

            if (config == null)
            {
                throw new ArgumentException("Invalid pipeline configuration JSON");
            }

            var builder = PipelineBuilder.New();
 
            foreach (var step in config.Config.Steps)
            {
                var stepObj = scope.ServiceProvider.GetRequiredService(Type.GetType(step.Type)!);

                builder.SetNext(stepObj as IPipelineStep);

                builder.WithDefaultRetryHandler(step.KernelOptions.SemanticOptions);
                builder.WithKernel(step.KernelOptions.SemanticOptions, step.KernelOptions.UseRandom ? new RandomServiceSelector() : null);

 
                if (mcpFunctions != null)
                {
                    foreach (var func in mcpFunctions)
                    {

                        var functionName = func.Key.Replace("-", "_");

                        builder.GetKernelBuilder().Plugins.AddFromFunctions(functionName, func.Value);
                    }
                }
                 
                if (step.KernelOptions.Plugins != default && step.KernelOptions.Plugins.Any())
                {
                    foreach (var pType in step.KernelOptions.Plugins)
                    {
                        var pluginInstance = ResolveFromDiByTypeName(scope.ServiceProvider, pType);

                        builder.WithPlugin(pluginInstance);
                    }
                }

                builder.AttachKernel();

                if (step.Filters != null && step.Filters.Any())
                {
                    foreach (var fi in step.Filters)
                    {
                        var filterObj = ResolveFromDiByTypeName(scope.ServiceProvider, fi.Type) as IMessageFilter;
                        builder.AddFilter(filterObj!);
                    }
                }

                if (step.Workers != default && step.Workers.Any())
                {
                    foreach (var w in step.Workers)
                    {
                        var workerObj = scope.ServiceProvider.GetRequiredService(Type.GetType(w.Type
                            )!) as ISerinaWorker;

                        builder.AddWorker(workerObj);
                    }
                }

                if (step.Reducers != default && step.Reducers.Any())
                {
                    foreach (var reducer in step.Reducers)
                    {
                        var reducerObj = ResolveFromDiByTypeName(scope.ServiceProvider, reducer) as ISerinaReducer;

                        builder.AddReducer(reducerObj);
                    }
                }

                if (step.Config != null)
                {
                    builder.AddConfig(step.Config);
                }
            }

            if (config.Name != default)
            {
                builder.WithName(config.Name);
            }

            return builder.Build();
        }


        public static object ResolveFromDiByTypeName(
    IServiceProvider serviceProvider,
    string typeName)
        {
            if (string.IsNullOrWhiteSpace(typeName))
                throw new ArgumentException("Type name is empty", nameof(typeName));

            // 1. Найти Type по строке (во всех загруженных assembly)
            var targetType = AppDomain.CurrentDomain
                .GetAssemblies()
                .SelectMany(a =>
                {
                    try { return a.GetTypes(); }
                    catch (ReflectionTypeLoadException e)
                    {
                        return e.Types.Where(t => t != null)!;
                    }
                })
                .FirstOrDefault(t =>
                    t.FullName == typeName ||
                    t.Name == typeName);

            if (targetType == null)
                throw new InvalidOperationException($"Type not found: {typeName}");

            // 2. Попытка получить напрямую из DI
            var service = serviceProvider.GetService(targetType);
            if (service != null)
                return service;

            // 3. Если это интерфейс — ищем его реализацию в DI
            if (targetType.IsInterface || targetType.IsAbstract)
            {
                var candidates = AppDomain.CurrentDomain
                    .GetAssemblies()
                    .SelectMany(a =>
                    {
                        try { return a.GetTypes(); }
                        catch (ReflectionTypeLoadException e)
                        {
                            return e.Types.Where(t => t != null)!;
                        }
                    })
                    .Where(t =>
                        !t.IsAbstract &&
                        targetType.IsAssignableFrom(t))
                    .ToList();

                foreach (var impl in candidates)
                {
                    var resolved = serviceProvider.GetService(impl);
                    if (resolved != null)
                        return resolved;
                }

                throw new InvalidOperationException(
                    $"No registered implementation found in DI for {typeName}");
            }

            // 4. Последний шанс — создать через ActivatorUtilities
            return ActivatorUtilities.CreateInstance(serviceProvider, targetType);
        }


    }
}
