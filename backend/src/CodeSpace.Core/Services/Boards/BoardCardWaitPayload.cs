using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Single source of truth for serializing <c>board.wait_card</c> outputs and resume payloads across all
/// paths: immediate return (<c>BoardWaitCardNode</c>), live notification (<see cref="BoardCardWaitNotifier"/>),
/// scheduled deadline timeout, and stranded/expired reconciler recovery.
/// Always serializes nested enums (such as <c>card.status</c> and <c>card.completionPolicy</c>) as strings
/// so downstream workflow expressions observe identical shapes regardless of timing.
/// </summary>
public static class BoardCardWaitPayload
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static object Build(
        BoardCardDto? card,
        bool timedOut,
        DateTimeOffset? deadlineAt = null,
        Guid? cardId = null,
        BoardCardWaitCondition? waitFor = null,
        long? parkedAtEventSequence = null)
    {
        if (timedOut || deadlineAt.HasValue || cardId.HasValue || waitFor.HasValue || parkedAtEventSequence.HasValue)
        {
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["card"] = card,
                ["status"] = card?.Status.ToString(),
                ["prUrl"] = card?.PrUrl,
                ["deliverySummary"] = card?.DeliverySummary,
                ["branchName"] = card?.ProducedBranch,
                ["repositoryId"] = card?.RepositoryId,
                ["projectId"] = card?.ProjectId,
                ["changedFilesCount"] = card?.ChangedFilesCount,
                ["defaultBranch"] = card?.RepositoryDefaultBranch,
                ["timedOut"] = timedOut,
            };

            var resolvedCardId = cardId ?? card?.Id;
            if (resolvedCardId.HasValue) payload["cardId"] = resolvedCardId.Value;
            if (waitFor.HasValue) payload["waitFor"] = waitFor.Value.ToString();
            if (deadlineAt.HasValue) payload["deadlineAt"] = deadlineAt.Value;
            if (parkedAtEventSequence.HasValue) payload["parkedAtEventSequence"] = parkedAtEventSequence.Value;

            return payload;
        }

        return new
        {
            card,
            status = card?.Status.ToString(),
            prUrl = card?.PrUrl,
            deliverySummary = card?.DeliverySummary,
            branchName = card?.ProducedBranch,
            repositoryId = card?.RepositoryId,
            projectId = card?.ProjectId,
            changedFilesCount = card?.ChangedFilesCount,
            defaultBranch = card?.RepositoryDefaultBranch,
            timedOut,
        };
    }

    public static string Serialize(
        BoardCardDto? card,
        bool timedOut,
        DateTimeOffset? deadlineAt = null,
        Guid? cardId = null,
        BoardCardWaitCondition? waitFor = null,
        long? parkedAtEventSequence = null) =>
        JsonSerializer.Serialize(Build(card, timedOut, deadlineAt, cardId, waitFor, parkedAtEventSequence), JsonOptions);

    public static JsonElement ToElement(
        BoardCardDto? card,
        bool timedOut,
        DateTimeOffset? deadlineAt = null,
        Guid? cardId = null,
        BoardCardWaitCondition? waitFor = null,
        long? parkedAtEventSequence = null) =>
        JsonSerializer.SerializeToElement(Build(card, timedOut, deadlineAt, cardId, waitFor, parkedAtEventSequence), JsonOptions);

    public static bool TryReadCardId(JsonElement payload, out Guid cardId)
    {
        if (payload.ValueKind == JsonValueKind.Object)
        {
            if (payload.TryGetProperty("cardId", out var idEl)
                && idEl.ValueKind == JsonValueKind.String
                && Guid.TryParse(idEl.GetString(), out cardId)
                && cardId != Guid.Empty)
            {
                return true;
            }

            if (payload.TryGetProperty("card", out var cardEl)
                && cardEl.ValueKind == JsonValueKind.Object
                && cardEl.TryGetProperty("id", out var nestedId)
                && nestedId.ValueKind == JsonValueKind.String
                && Guid.TryParse(nestedId.GetString(), out cardId)
                && cardId != Guid.Empty)
            {
                return true;
            }
        }

        cardId = Guid.Empty;
        return false;
    }

    public static bool TryReadDeadlineAt(JsonElement payload, out DateTimeOffset deadlineAt)
    {
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("deadlineAt", out var el)
            && el.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(el.GetString(), out deadlineAt))
        {
            return true;
        }
        deadlineAt = default;
        return false;
    }

    public static bool TryReadParkedAtEventSequence(JsonElement payload, out long sequence)
    {
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("parkedAtEventSequence", out var el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt64(out sequence)
            && sequence >= 0)
        {
            return true;
        }

        sequence = 0;
        return false;
    }

    public static long? ReadParkedAtEventSequence(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return TryReadParkedAtEventSequence(doc.RootElement, out var seq) ? seq : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static Dictionary<string, JsonElement> ToNodeOutputs(BoardCardDto? card, bool timedOut) =>
        new()
        {
            ["card"] = JsonSerializer.SerializeToElement(card, JsonOptions),
            ["status"] = JsonSerializer.SerializeToElement(card?.Status.ToString(), JsonOptions),
            ["prUrl"] = JsonSerializer.SerializeToElement(card?.PrUrl, JsonOptions),
            ["deliverySummary"] = JsonSerializer.SerializeToElement(card?.DeliverySummary, JsonOptions),
            ["branchName"] = JsonSerializer.SerializeToElement(card?.ProducedBranch, JsonOptions),
            ["repositoryId"] = JsonSerializer.SerializeToElement(card?.RepositoryId, JsonOptions),
            ["projectId"] = JsonSerializer.SerializeToElement(card?.ProjectId, JsonOptions),
            ["changedFilesCount"] = JsonSerializer.SerializeToElement(card?.ChangedFilesCount, JsonOptions),
            ["defaultBranch"] = JsonSerializer.SerializeToElement(card?.RepositoryDefaultBranch, JsonOptions),
            ["timedOut"] = JsonSerializer.SerializeToElement(timedOut, JsonOptions),
        };

    public static object BuildTerminalFailure(BoardCardDto? card, string terminalReason, string errorMessage) => new
    {
        card,
        status = card?.Status.ToString(),
        prUrl = card?.PrUrl,
        deliverySummary = card?.DeliverySummary,
        timedOut = false,
        terminalReason,
        error = errorMessage,
    };

    public static string SerializeTerminalFailure(BoardCardDto? card, string terminalReason, string errorMessage) =>
        JsonSerializer.Serialize(BuildTerminalFailure(card, terminalReason, errorMessage), JsonOptions);

    public static bool TryReadTerminalError(JsonElement payload, out string errorMessage)
    {
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("error", out var errEl)
            && errEl.ValueKind == JsonValueKind.String)
        {
            var text = errEl.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                errorMessage = text;
                return true;
            }
        }
        errorMessage = string.Empty;
        return false;
    }
}
