using Microsoft.KernelMemory;
using System.Collections.Concurrent;

namespace Serina.Semantic.Ai.Pipelines.Utils
{
    public class MemoryRegister
    {
        private static readonly ConcurrentDictionary<string, IKernelMemory> MemoryKernels = new(StringComparer.Ordinal);

        public static bool Exists(string name) => !string.IsNullOrWhiteSpace(name) && MemoryKernels.ContainsKey(name);

        public static IKernelMemory Get(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

            if (MemoryKernels.TryGetValue(name, out var memory))
            {
                return memory;
            }

            throw new KeyNotFoundException($"Memory kernel '{name}' was not found.");
        }

        public static void Add(string name, IKernelMemory memory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(memory);

            MemoryKernels[name] = memory;
        }
    }
}
