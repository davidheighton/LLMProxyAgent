namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// Local model servers a brain can use. <see cref="ModelConfiguration.Provider"/> names one of these.
/// </summary>
public static class LlmBackends
{
    /// <summary>Ollama's native <c>/api/chat</c> API.</summary>
    public const string Ollama = "Ollama";
    public const string FastPilotModel = "qwen3:0.6b";
    public const string StrategicModel = "qwen3:4b";

    public static bool IsOllamaModel(ModelConfiguration configuration, string tag) =>
        Normalize(configuration.Provider) == Ollama &&
        configuration.Model.Equals(tag, StringComparison.OrdinalIgnoreCase);

    public static ModelConfiguration ForPilot(ModelConfiguration configuration)
    {
        bool? think = PilotThinking(configuration);
        bool fast = think == false && IsOllamaModel(configuration, FastPilotModel);
        return configuration with
        {
            Think = think,
            MaxTokens = configuration.MaxTokens ?? (fast ? 512 : 2048),
            Temperature = configuration.Temperature ?? (fast ? 0.2 : null)
        };
    }

    public static ModelConfiguration ForStrategicReview(ModelConfiguration configuration) =>
        IsOllamaModel(configuration, StrategicModel) && configuration.Think != true
            ? configuration with
            {
                Think = false,
                MaxTokens = configuration.MaxTokens ?? 2048,
                Temperature = configuration.Temperature ?? 0.3
            }
            : configuration;

    public static bool? PilotThinking(ModelConfiguration configuration)
    {
        if (configuration.Think.HasValue || IsLlamaCpp(configuration) ||
            !configuration.Model.StartsWith("qwen3", StringComparison.OrdinalIgnoreCase))
            return configuration.Think;
        return !configuration.Model.Equals(FastPilotModel, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>llama.cpp's <c>llama-server</c>, through its OpenAI-compatible <c>/v1/chat/completions</c> API.</summary>
    public const string LlamaCpp = "LlamaCpp";

    public static bool IsSupported(string? provider) => Normalize(provider) is not null;

    /// <summary>Returns the canonical backend name, or null for an unknown provider.</summary>
    public static string? Normalize(string? provider) =>
        provider?.Trim().ToLowerInvariant() switch
        {
            "ollama" => Ollama,
            "llamacpp" or "llama.cpp" or "llama-cpp" or "llama-server" or "llamaserver" => LlamaCpp,
            _ => null
        };

    public static bool IsLlamaCpp(ModelConfiguration configuration) =>
        Normalize(configuration?.Provider) == LlamaCpp;
}
