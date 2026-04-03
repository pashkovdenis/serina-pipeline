using Serina.Semantic.Ai.Pipelines.Interfaces;
using System.Collections.Concurrent;

namespace Serina.Semantic.Ai.Pipelines.Utils
{
    public static class PipelineRegistry
    {
        private static readonly ConcurrentDictionary<string, IPipelineStep> Steps = new(StringComparer.Ordinal);

        public static bool Exists(string name) => !string.IsNullOrWhiteSpace(name) && Steps.ContainsKey(name);

        public static IPipelineStep Get(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

            if (Steps.TryGetValue(name, out var step))
            {
                return step;
            }

            throw new KeyNotFoundException($"Pipeline '{name}' was not found in the registry.");
        }

        public static void Add(string name, IPipelineStep step)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(step);

            Steps[name] = step;
        }
    }
}
