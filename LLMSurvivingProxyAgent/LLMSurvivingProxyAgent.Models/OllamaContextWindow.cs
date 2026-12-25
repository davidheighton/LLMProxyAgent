using System.Text.Json.Serialization;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Models;

/// <summary>
/// One context size per model. Ollama otherwise loads every model at its maximum (40,960 tokens for qwen3), which
/// put the 8b Strategic model and the 1.7b Pilot over 16 GB of VRAM together, so each call evicted the other and
/// the Pilot waited out the Strategic review. Every caller of a given model must send the same size, or Ollama
/// reloads the model on each switch.
/// </summary>
public static class OllamaContextWindow
{
    // Pilot prompts reach ~31k characters (~10k tokens); Strategic reviews reach ~64k characters (~20k tokens).
    public const int SmallModelTokens = 16_384;
    public const int LargeModelTokens = 24_576;

    public static int For(string model)
    {
        string name = model.ToLowerInvariant();
        if (name == LlmBackends.StrategicModel)
            return LargeModelTokens;
        return name.Contains(":0.6b") || name.Contains(":1.7b") || name.Contains(":4b") || name.Contains(":1b") ||
               name.Contains(":3b")
            ? SmallModelTokens
            : LargeModelTokens;
    }
}

/// <summary>Ollama request options carrying only the context size.</summary>
public sealed record OllamaContextOptions([property: JsonPropertyName("num_ctx")] int NumCtx);
