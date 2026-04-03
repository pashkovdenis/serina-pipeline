# Serina.Semantic.Ai.Pipelines

Composable Semantic Kernel pipeline primitives for chat, streaming, reducers, filters, workers, and memory-backed enrichment on .NET 8.

## Highlights

- Build sequential AI processing pipelines without changing step interfaces
- Stream chat responses through channel-backed pipeline streams
- Apply reducers, filters, and workers as internal pipeline middleware
- Integrate Semantic Kernel, AutoGen, Ollama, Azure OpenAI, and Kernel Memory

## Package Notes

- Targets `net8.0`
- Ships as a prerelease package while it depends on prerelease Semantic Kernel components
- Intended for host applications that register pipeline steps and plugins in DI
