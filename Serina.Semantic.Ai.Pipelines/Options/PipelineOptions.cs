namespace Serina.Semantic.Ai.Pipelines.Options
{
    using Serina.Semantic.Ai.Pipelines.SemanticKernel;
    using System.Collections.Generic;

    public class Pipeline
    {
        public string Name { get; set; } = string.Empty;
        public List<Step> Steps { get; set; } = new();
    }

    public class Step
    {
        public KernelOptions KernelOptions { get; set; } = new();
        public string Type { get; set; } = string.Empty;
        public List<Worker> Workers { get; set; } = new();
        public List<Filter> Filters { get; set; } = new();
        public List<string> Reducers { get; set; } = new();
        public object Config { get; set; } = default!;

        public int MemoryMode { get; set; } = 0;

    }

    public class KernelOptions
    {
        public SemanticKernelOptions SemanticOptions { get; set; } = new();
        public List<string> Plugins { get; set; } = new();
        public bool UseRandom { get; set; }
    }

    public class Worker
    {
        public string Type { get; set; } = string.Empty;
    }

    public class Filter
    {
        public string Type { get; set; } = string.Empty;
    }
}
