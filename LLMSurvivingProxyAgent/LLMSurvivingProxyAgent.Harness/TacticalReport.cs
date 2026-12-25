using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using Microsoft.Data.Sqlite;

namespace LLMSurvivingProxyAgent.Harness;

public sealed record TacticalObservation(string Phase, DateTimeOffset At, JsonElement Evidence);
public sealed record TacticalTimeline(string OperationId, string Epoch, string Kind, string Disposition,
    bool CompleteSequence, IReadOnlyList<TacticalObservation> Events);
public sealed record ShadowComparison(string OperationId, string Model, string Judgment, string? Option,
    double ElapsedMs, int? InputTokens = null, int? OutputTokens = null, string? Reason = null,
    bool QueriedBuyer = false, double? DecodeTokensPerSecond = null);

public sealed record MovementControl(int PilotSelected, int PilotConfirmedAsProposed,
    int PolicyFallback, int PolicyOverride, int SingleExit, int MultiExit, int ConfirmedNonDefault,
    int WithoutExplorationOptions, int MissingSelection)
{
    public static MovementControl Summarize(IEnumerable<TacticalTimeline> timelines)
    {
        int pilot = 0, confirmed = 0, fallback = 0, replaced = 0, single = 0, multiple = 0,
            changed = 0, unclassified = 0, missing = 0;
        foreach (var movement in timelines.Where(t => t.Kind == "movement"))
        {
            var first = movement.Events[0];
            if (first.Phase != "Selected" || !first.Evidence.TryGetProperty("source", out var source))
            {
                missing++;
                continue;
            }
            var origin = source.GetString();
            if (origin == nameof(TrajectoryDecisionSource.PilotFallbackToPolicy)) fallback++;
            if (origin == nameof(TrajectoryDecisionSource.PilotOverriddenByPolicy)) replaced++;
            bool fromPilot = origin == nameof(TrajectoryDecisionSource.Pilot);
            if (fromPilot) pilot++;
            var last = movement.Events[^1].Evidence;
            bool matched = fromPilot && movement.CompleteSequence && movement.Disposition == "Confirmed" &&
                first.Evidence.GetProperty("proposedTarget").GetInt32() is > 0 and var target &&
                last.GetProperty("submittedTarget").GetInt32() == target &&
                last.GetProperty("observedSector").GetInt32() == target;
            if (matched) confirmed++;
            if (!first.Evidence.TryGetProperty("explorationOptions", out var exits) ||
                exits.ValueKind != JsonValueKind.Array || exits.GetArrayLength() == 0)
                unclassified++;
            else if (exits.GetArrayLength() == 1)
                single++;
            else
            {
                multiple++;
                if (matched && exits[0].GetInt32() != last.GetProperty("observedSector").GetInt32())
                    changed++;
            }
        }
        return new(pilot, confirmed, fallback, replaced, single, multiple, changed, unclassified, missing);
    }
}

public sealed record TacticalReport(
    int Movements, int EconomicBoundaries, int Multiple, int Indeterminate, int CooldownPreemptions,
    int IncompleteSequences, IReadOnlyList<TacticalTimeline> Timeline, IReadOnlyList<ShadowComparison> Shadow)
{
    public MovementControl Control => MovementControl.Summarize(Timeline);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<TacticalReport> ReadAsync(string directory, string episodeId,
        ModelConfiguration? model, int samples, HttpClient http, CancellationToken token)
    {
        if (samples is < 1 or > 100)
            throw new ArgumentException("Samples must be between 1 and 100.");
        if (model is not null && !model.Endpoint.IsLoopback)
            throw new ArgumentException("Tactical replay requires a loopback endpoint.");
        string connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "trajectories.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString();
        List<TacticalTimeline> timelines = [];
        await using (var db = new SqliteConnection(connection))
        {
            await db.OpenAsync(token);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='tactical_events'";
            if (await command.ExecuteScalarAsync(token) is null)
                throw new InvalidDataException("No tactical journal yet. Collect observations with a current managed episode first.");
            command.CommandText = """
                SELECT operation_id,kind,sequence,at_utc,phase,terminal,evidence,epoch
                FROM tactical_events WHERE episode_id=$id ORDER BY operation_id,sequence
                """;
            command.Parameters.AddWithValue("$id", episodeId);
            await using var reader = await command.ExecuteReaderAsync(token);
            List<TacticalObservation> events = [];
            string? operation = null;
            string kind = "";
            string epoch = "";
            string? terminal = null;
            bool intact = true;
            void Finish()
            {
                if (operation is not null)
                    timelines.Add(new(operation, epoch, kind, terminal ?? "Unresolved", intact, events));
            }
            while (await reader.ReadAsync(token))
            {
                if (operation != reader.GetString(0))
                {
                    Finish();
                    operation = reader.GetString(0);
                    kind = reader.GetString(1);
                    epoch = reader.GetString(7);
                    events = [];
                    terminal = null;
                    intact = true;
                }
                intact &= reader.GetInt32(2) == events.Count + 1 && terminal is null;
                string phase = reader.GetString(4);
                events.Add(new(phase, reader.GetDateTimeOffset(3), JsonSerializer.Deserialize<JsonElement>(reader.GetString(6))));
                if (reader.GetBoolean(5))
                    terminal = phase;
            }
            Finish();
        }
        if (timelines.Count == 0)
            throw new InvalidDataException("No recorded observations for this episode. Enable Tactical:Observe before collection.");
        timelines = timelines.OrderBy(t => t.Events[0].At).ThenBy(t => t.OperationId, StringComparer.Ordinal).ToList();
        var latestEpoch = timelines[^1].Epoch;
        for (int i = 0; i < timelines.Count; i++)
        {
            var timeline = timelines[i];
            if (timeline.Disposition == "Unresolved" && timeline.Epoch != latestEpoch)
                timelines[i] = timeline with { Disposition = "Unknown" };
        }
        var economic = timelines.Where(t => t.Kind == "economic").ToArray();
        var multiple = economic.Where(t => t.CompleteSequence && t.Events[0].Phase == "Multiple").ToArray();
        List<ShadowComparison> shadow = [];
        if (model is not null)
        {
            var chat = new LlmChatClient(http);
            foreach (var entry in multiple.Where(t => t.Events.Any(e => e.Phase == "PolicyPreferred")).Take(samples))
                shadow.Add(await CompareAsync(chat, LlmBackends.ForPilot(model), entry, token));
            if (shadow.Count == 0)
                throw new InvalidDataException("No complete economic forks with a recorded policy choice. No model requests sent.");
        }
        return new(timelines.Count(t => t.Kind == "movement"), economic.Length, multiple.Length,
            economic.Count(t => !t.CompleteSequence || t.Events[0].Phase == "Indeterminate"),
            multiple.Count(t => t.Events.Any(e => e.Phase == "Bypassed")),
            timelines.Count(t => !t.CompleteSequence), timelines, shadow);
    }

    private static async Task<ShadowComparison> CompareAsync(LlmChatClient chat, ModelConfiguration model,
        TacticalTimeline timeline, CancellationToken token)
    {
        // Only the issue-time projection crosses the model boundary. Never pass the timeline or policy ranking.
        var initial = timeline.Events[0].Evidence;
        var options = initial.GetProperty("options").Deserialize<EconomicOption[]>(Json) ?? [];
        if (initial.GetProperty("version").GetInt32() != EconomicFork.Version ||
            !options.Any(o => o.Kind == EconomicOptionKind.Sell) || !options.Any(o => o.Kind == EconomicOptionKind.Travel))
            throw new InvalidDataException("Unsupported or incomplete economic offer.");
        var policy = timeline.Events.First(e => e.Phase == "PolicyPreferred").Evidence;
        string? baseline = policy.GetProperty("action").GetString() switch
        {
            "TradeAtCurrentPort" => "sell",
            "TravelToSector" => $"travel:{policy.GetProperty("targetSector").GetInt32()}",
            _ => null
        };
        var issue = new
        {
            Version = EconomicFork.Version, Goal = initial.GetProperty("objective"), Sector = initial.GetProperty("sector"),
            Credits = initial.GetProperty("synchronizedCredits"), Turns = initial.GetProperty("turns"),
            Options = options.Select(o => new { o.Id, o.Kind, o.TargetSector, o.Product, o.Quantity, Proof = o.Id + ":proof" })
        };
        const string query = "query:buyer";
        JsonElement Schema(bool allowQuery) => JsonSerializer.SerializeToElement(new
        {
            type = "object", additionalProperties = false, required = new[] { "optionId", "proof", "reason" },
            properties = new
            {
                optionId = new { type = "string", @enum = options.Select(o => o.Id).Concat(allowQuery ? [query] : Array.Empty<string>()) },
                proof = new { type = "string", @enum = options.Select(o => o.Id + ":proof").Concat(allowQuery ? [query] : Array.Empty<string>()) },
                reason = new { type = "string", minLength = 1, maxLength = 256 }
            }
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var timer = Stopwatch.StartNew();
        bool queried = false;
        try
        {
            List<LlmChatMessage> messages =
            [
                new("system", "Choose one offered TradeWars approach. Compare selling cargo with moving one hop for a funded upgrade. Copy its exact optionId and proof. Give a short reason based only on supplied facts. Return JSON. To request the recorded buyer quantity once, set both optionId and proof to query:buyer."),
                new("user", JsonSerializer.Serialize(issue, Json))
            ];
            var response = await chat.ChatAsync(model, new LlmChatRequest("offline economic shadow",
                messages, Schema(true)), deadline.Token);
            var choice = JsonSerializer.Deserialize<ShadowAnswer>(response.Content, Json);
            int? input = response.PromptTokens, output = response.CompletionTokens;
            long? decode = response.DecodeNanoseconds;
            if (choice is { OptionId: query, Proof: query, Reason.Length: > 0 and <= 256 } &&
                !string.IsNullOrWhiteSpace(choice.Reason))
            {
                queried = true;
                messages.Add(new("assistant", response.Content));
                messages.Add(new("user", "Cached buyer evidence only. Now choose an operation. " +
                    JsonSerializer.Serialize(BuyerEvidence(initial, timeline.Events[0].At), Json)));
                response = await chat.ChatAsync(model, new LlmChatRequest("offline economic continuation",
                    messages, Schema(false)), deadline.Token);
                choice = JsonSerializer.Deserialize<ShadowAnswer>(response.Content, Json);
                input += response.PromptTokens;
                output += response.CompletionTokens;
                decode += response.DecodeNanoseconds;
            }
            deadline.Token.ThrowIfCancellationRequested();
            bool valid = choice is not null && options.Any(o => o.Id == choice.OptionId) &&
                choice.Proof == choice.OptionId + ":proof" && !string.IsNullOrWhiteSpace(choice.Reason) && choice.Reason.Length <= 256;
            string judgment = !valid ? "Invalid" : !options.Any(o => o.Id == baseline) ? "InvalidBaseline" :
                choice!.OptionId == baseline ? "Agreement" : "ValidDisagreement";
            return new(timeline.OperationId, model.Model, judgment, choice?.OptionId, timer.Elapsed.TotalMilliseconds,
                input, output, valid ? choice?.Reason : null, queried,
                decode > 0 && output.HasValue ? Math.Round(output.Value * 1e9 / decode.Value, 1) : null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(timeline.OperationId, model.Model, "Timeout", null, timer.Elapsed.TotalMilliseconds, QueriedBuyer: queried);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or InvalidDataException)
        {
            return new(timeline.OperationId, model.Model, ex is JsonException ? "Invalid" : "Unavailable",
                null, timer.Elapsed.TotalMilliseconds, Reason: ex.GetType().Name, QueriedBuyer: queried);
        }
    }

    private static object BuyerEvidence(JsonElement initial, DateTimeOffset issued)
    {
        DateTimeOffset? observed = initial.TryGetProperty("buyerObservedAt", out var time) &&
            time.ValueKind == JsonValueKind.String && time.TryGetDateTimeOffset(out var instant) ? instant : null;
        int? quantity = initial.TryGetProperty("buyerDemand", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int units) && units >= 0 ? units : null;
        bool future = observed > issued;
        bool fresh = observed.HasValue && !future && issued - observed.Value < TimeSpan.FromMinutes(15);
        return new
        {
            Source = "recorded-twx-port", ObservedAt = observed, FreshAtIssue = fresh,
            Status = fresh && quantity.HasValue ? "observed" : "unknown",
            Missing = quantity is null || observed is null,
            Contradiction = future ? "observation-after-issue" : null,
            Demand = fresh ? quantity : null
        };
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ShadowAnswer(string OptionId, string Proof, string Reason);
}
