using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Messages.Dtos.Boards;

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

    public static object Build(BoardCardDto? card, bool timedOut, DateTimeOffset? deadlineAt = null)
    {
        if (deadlineAt.HasValue)
        {
            return new
            {
                card,
                status = card?.Status.ToString(),
                prUrl = card?.PrUrl,
                deliverySummary = card?.DeliverySummary,
                timedOut,
                deadlineAt = deadlineAt.Value,
            };
        }

        return new
        {
            card,
            status = card?.Status.ToString(),
            prUrl = card?.PrUrl,
            deliverySummary = card?.DeliverySummary,
            timedOut,
        };
    }

    public static string Serialize(BoardCardDto? card, bool timedOut, DateTimeOffset? deadlineAt = null) =>
        JsonSerializer.Serialize(Build(card, timedOut, deadlineAt), JsonOptions);

    public static JsonElement ToElement(BoardCardDto? card, bool timedOut, DateTimeOffset? deadlineAt = null) =>
        JsonSerializer.SerializeToElement(Build(card, timedOut, deadlineAt), JsonOptions);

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

    public static Dictionary<string, JsonElement> ToNodeOutputs(BoardCardDto? card, bool timedOut) =>
        new()
        {
            ["card"] = JsonSerializer.SerializeToElement(card, JsonOptions),
            ["status"] = JsonSerializer.SerializeToElement(card?.Status.ToString(), JsonOptions),
            ["prUrl"] = JsonSerializer.SerializeToElement(card?.PrUrl, JsonOptions),
            ["deliverySummary"] = JsonSerializer.SerializeToElement(card?.DeliverySummary, JsonOptions),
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
