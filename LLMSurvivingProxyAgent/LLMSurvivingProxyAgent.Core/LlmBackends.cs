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
        bool fast = think == false && IsFastPilot(configuration);
        return configuration with
        {
            Think = think,
            MaxTokens = configuration.MaxTokens ?? (fast ? 512 : 2048),
            Temperature = configuration.Temperature ?? (fast ? 0.2 : null)
        };
    }

    public static ModelConfiguration ForStrategicReview(ModelConfiguration configuration) =>
        IsCompactStrategist(configuration) && configuration.Think != true
            ? configuration with
            {
                Think = false,
                MaxTokens = configuration.MaxTokens ?? 2048,
                Temperature = configuration.Temperature ?? 0.3
            }
            : configuration;

    public static bool? PilotThinking(ModelConfiguration configuration)
    {
        if (IsLmStudio(configuration))
            return configuration.Think ?? false; // its models think at length unless told not to
        if (configuration.Think.HasValue || IsLlamaCpp(configuration) ||
            !configuration.Model.StartsWith("qwen3", StringComparison.OrdinalIgnoreCase))
            return configuration.Think;
        return !configuration.Model.Equals(FastPilotModel, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>llama.cpp's <c>llama-server</c>, through its OpenAI-compatible <c>/v1/chat/completions</c> API.</summary>
    public const string LlamaCpp = "LlamaCpp";

    /// <summary>LM Studio's local server (the LM Studio or Bionic app), through <c>/v1/chat/completions</c>.</summary>
    public const string LmStudio = "LmStudio";

    public static bool IsLmStudio(ModelConfiguration configuration) =>
        Normalize(configuration?.Provider) == LmStudio;

    /// <summary>A pilot model so small that it gets the short prompts and tight limits written for qwen3:0.6b.</summary>
    public static bool IsFastPilot(ModelConfiguration configuration) =>
        IsOllamaModel(configuration, FastPilotModel) ||
        IsLmStudio(configuration) && (HasSize(configuration.Model, "0.6b") || HasSize(configuration.Model, "0.8b"));

    /// <summary>
    /// Whether the pilot gets the short prompt for its routine choices. Every LM Studio model does: with the full one, 23,000 characters of
    /// rules, the 9B Defiant held in three of four cases that required a move and twice chose travelToSector with target 0; with the short one
    /// it moved or traded in all of them, in 4.2 seconds instead of 5.5 (trial of 2026-12-28).
    /// </summary>
    public static bool UsesShortPilotPrompt(ModelConfiguration configuration) => IsFastPilot(configuration) || IsLmStudio(configuration);

    /// <summary>A strategist of about four billion parameters, which gets the concise instructions written for qwen3:4b.</summary>
    public static bool IsCompactStrategist(ModelConfiguration configuration) =>
        IsOllamaModel(configuration, StrategicModel) || IsLmStudio(configuration) && HasSize(configuration.Model, "4b");

    /// <summary>Whether a model key such as "qwen3.5-4b" names this size: "4b" is not found in "14b" or "0.4b".</summary>
    private static bool HasSize(string model, string size)
    {
        int at = model.IndexOf(size, StringComparison.OrdinalIgnoreCase);
        return at == 0 || at > 0 && !char.IsDigit(model[at - 1]) && model[at - 1] != '.';
    }

    public static bool IsSupported(string? provider) => Normalize(provider) is not null;

    /// <summary>Returns the canonical backend name, or null for an unknown provider.</summary>
    public static string? Normalize(string? provider) =>
        provider?.Trim().ToLowerInvariant() switch
        {
            "ollama" => Ollama,
            "llamacpp" or "llama.cpp" or "llama-cpp" or "llama-server" or "llamaserver" => LlamaCpp,
            "lmstudio" or "lm-studio" or "lm studio" or "bionic" => LmStudio,
            _ => null
        };

    public static bool IsLlamaCpp(ModelConfiguration configuration) =>
        Normalize(configuration?.Provider) == LlamaCpp;
}
