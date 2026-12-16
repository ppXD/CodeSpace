using System.Buffers.Text;
using System.Text;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Opaque keyset cursor for board card listing — the <c>(created_date, id)</c> of the last row on a page.
/// Next page returns cards ordering strictly after this row under <c>(created_date DESC, id DESC)</c>,
/// keeping pagination stable under concurrent inserts and deterministic when rows share a timestamp.
/// </summary>
public readonly record struct BoardCardCursor(DateTimeOffset CreatedDate, Guid Id)
{
    public string Encode()
    {
        var raw = $"{CreatedDate.UtcTicks}:{Id:N}";
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(raw));
    }

    public static BoardCardCursor? Decode(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;

        try
        {
            var raw = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor.Trim()));
            var sep = raw.IndexOf(':');
            if (sep > 0
                && long.TryParse(raw.AsSpan(0, sep), out var ticks)
                && Guid.TryParseExact(raw.AsSpan(sep + 1), "N", out var id))
            {
                return new BoardCardCursor(new DateTimeOffset(ticks, TimeSpan.Zero), id);
            }
        }
        catch (FormatException)
        {
            // Fall through to throw Invalid below.
        }
        catch (ArgumentOutOfRangeException)
        {
            // Invalid tick count — fall through to throw Invalid below.
        }

        throw BoardException.Invalid("Invalid board cards cursor.");
    }
}
