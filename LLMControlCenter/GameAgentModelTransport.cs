using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MTC;

/// <summary>
/// Shared HTTP transport for the game-agent model providers (LM Studio, Ollama,
/// OpenAI, Anthropic). Owns the single shared HttpClient, response validation,
/// small JSON numeric reads, and the local-observer fallback so each provider
/// adapter only describes its request payload and response extraction.
/// </summary>
internal static class GameAgentModelTransport
{
    internal static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = GameAgentProviders.RequestTimeout,
    };

    /// <summary>
    /// Sends <paramref name="request"/>, reads the response body, validates the
    /// status code, extracts the assistant content via <paramref name="extractContent"/>,
    /// and rejects empty content so the caller can fall back to the local observer.
    /// Returns both the raw body (for usage extraction) and the content.
    /// </summary>
    internal static async Task<(string Body, string Content)> PostAndReadContentAsync(
        string providerName,
        HttpRequestMessage request,
        Func<string, string> extractContent,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SharedHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{providerName} returned {(int)response.StatusCode}: {GameAgentProviders.Trim(body, 240)}");

        string content = extractContent(body);
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException($"{providerName} returned an empty assistant message: {GameAgentProviders.Trim(body, 360)}");

        return (body, content);
    }

    /// <summary>Builds the standardized reply annotation appended when a provider call falls back.</summary>
    internal static string BuildFallbackNotice(string providerName, Exception ex)
        => $"[{providerName} unavailable: {DescribeTransportError(ex)}]";

    /// <summary>Builds a transport error message, including the root exception when it differs.</summary>
    internal static string DescribeTransportError(Exception ex)
    {
        Exception root = ex.GetBaseException();
        return ReferenceEquals(root, ex) ? ex.Message : $"{ex.Message} ({root.GetType().Name}: {root.Message})";
    }

    /// <summary>Reads an optional JSON numeric property as a nullable Int64.</summary>
    internal static long? ReadInt64(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out JsonElement value) &&
           value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt64(out long count)
            ? count
            : null;
}

/// <summary>
/// Wraps the shared transport plumbing with the fallback behavior shared by the
/// OpenAI-compatible, Ollama, and Anthropic adapters: any non-cancellation
/// exception falls back to the local observer model and annotates the reply.
/// </summary>
internal abstract class FallbackGameAgentModel : IGameAgentModel
{
    private readonly string _providerName;
    private readonly IGameAgentModel _fallback;

    protected FallbackGameAgentModel(string providerName, IGameAgentModel fallback)
    {
        _providerName = providerName;
        _fallback = fallback;
    }

    protected string ProviderName => _providerName;

    protected abstract Task<GameAgentModelReply> SendAsync(GameAgentModelRequest request, CancellationToken cancellationToken);

    public async Task<GameAgentModelReply> AskAsync(GameAgentModelRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            GameAgentModelReply fallback = await _fallback.AskAsync(request, cancellationToken).ConfigureAwait(false);
            return new GameAgentModelReply
            {
                Content = fallback.Content + "\n\n" + GameAgentModelTransport.BuildFallbackNotice(_providerName, ex),
                UsedExternalModel = false,
                Status = "local-observer fallback",
            };
        }
    }
}