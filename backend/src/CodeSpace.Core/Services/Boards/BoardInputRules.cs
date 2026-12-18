using System.Security.Cryptography;
using System.Text;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Input rules shared by the board services: column-length limits (so oversized input is a 400, not a
/// database 500), URL scheme allow-listing (PR/source links are rendered as anchors), and lease-token digests.
/// </summary>
public static class BoardInputRules
{
    public const int ClientInstanceIdMaxLength = 128;
    public const int AgentNameMaxLength = 128;
    public const int SourceTypeMaxLength = 64;
    public const int SourceIdMaxLength = 256;
    public const int UrlMaxLength = 2048;
    public const int ProgressMessageMaxLength = 16_000;
    public const int CardDescriptionMaxLength = 64_000;
    public const int ProgressPhaseMaxLength = 64;
    public const int MinProgressPercent = 0;
    public const int MaxProgressPercent = 100;
    public const int MaxLabelsPerCard = 32;
    public const int DefaultCardPageSize = 200;
    public const int MaxCardPageSize = 500;
    public const int MinLeaseTtlSeconds = 60;
    public const int MaxLeaseTtlSeconds = 86400;
    public const int MinSortOrder = 0;
    public const int MaxSortOrder = 1_000_000;

    /// <summary>Trims; returns null for blank; throws Invalid when longer than <paramref name="maxLength"/>.</summary>
    public static string? OptionalText(string? value, int maxLength, string field)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > maxLength)
            throw BoardException.Invalid($"{field} cannot exceed {maxLength} characters.");
        return trimmed;
    }

    /// <summary>
    /// Trims; returns null for blank; accepts only absolute http(s) URLs. Anything else (e.g. <c>javascript:</c>)
    /// is rejected because these values are rendered as links in the board UI.
    /// </summary>
    public static string? OptionalHttpUrl(string? value, string field)
    {
        var trimmed = OptionalText(value, UrlMaxLength, field);
        if (trimmed == null) return null;
        if (Encoding.UTF8.GetByteCount(trimmed) > UrlMaxLength)
            throw BoardException.Invalid($"{field} cannot exceed {UrlMaxLength} UTF-8 bytes.");
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw BoardException.Invalid($"{field} must be an absolute http(s) URL.");
        }
        return trimmed;
    }

    /// <summary>Validates a requested lease TTL and caps it at the board's default lease TTL.</summary>
    public static int ResolveLeaseTtl(int? requestedSeconds, int boardDefaultSeconds)
    {
        var cap = Math.Clamp(boardDefaultSeconds, MinLeaseTtlSeconds, MaxLeaseTtlSeconds);
        if (requestedSeconds is null) return cap;
        if (requestedSeconds is < MinLeaseTtlSeconds or > MaxLeaseTtlSeconds)
            throw BoardException.Invalid($"Lease TTL must be between {MinLeaseTtlSeconds} and {MaxLeaseTtlSeconds} seconds.");
        return Math.Min(requestedSeconds.Value, cap);
    }

    /// <summary>Lowercase hex SHA-256 of a lease token (what is stored and compared).</summary>
    public static string LeaseTokenDigest(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim())));
}
