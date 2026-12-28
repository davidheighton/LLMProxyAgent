using System.Text.Json;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>What startup asks a brain's model server: where its models are listed, and whether the brain's model is among them.</summary>
public static class LocalModelServer
{
    public static string DisplayName(ModelConfiguration brain) => LlmBackends.Normalize(brain.Provider) switch
    {
        LlmBackends.LmStudio => "LM Studio",
        LlmBackends.LlamaCpp => "llama.cpp",
        _ => "Ollama"
    };

    public static Uri ModelsEndpoint(ModelConfiguration brain) =>
        new(brain.Endpoint.ToString().TrimEnd('/') + (LlmBackends.Normalize(brain.Provider) is LlmBackends.LmStudio or LlmBackends.LlamaCpp
            ? "/v1/models"
            : "/api/tags"));

    /// <summary>Reads Ollama's <c>models[].name</c> or the OpenAI-style <c>data[].id</c>.</summary>
    public static bool Lists(JsonElement root, string model)
    {
        return Named("models", "name") || Named("data", "id");

        bool Named(string list, string key) =>
            root.TryGetProperty(list, out JsonElement items) && items.ValueKind == JsonValueKind.Array &&
            items.EnumerateArray().Any(item => item.TryGetProperty(key, out JsonElement name) && name.ValueKind == JsonValueKind.String &&
                string.Equals(name.GetString(), model, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The program that starts the server; null for llama.cpp, which has its own startup service.</summary>
    public static (string File, string[] Arguments)? StartCommand(ModelConfiguration brain, string userProfile) =>
        LlmBackends.Normalize(brain.Provider) switch
        {
            LlmBackends.LmStudio => (Path.Combine(userProfile, ".lmstudio", "bin", OperatingSystem.IsWindows() ? "lms.exe" : "lms"),
                ["server", "start", "--port", brain.Endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)]),
            LlmBackends.LlamaCpp => null,
            _ => ("ollama", ["serve"])
        };
}
