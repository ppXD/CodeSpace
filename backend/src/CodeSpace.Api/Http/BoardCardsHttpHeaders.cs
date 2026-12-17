namespace CodeSpace.Api.Http;

/// <summary>Canonical pagination response headers emitted by the backwards-compatible board cards array endpoint.</summary>
public static class BoardCardsHttpHeaders
{
    public const string HasMore = "X-Has-More";
    public const string NextCursor = "X-Next-Cursor";

    public static readonly string[] PaginationResponseHeaders = { HasMore, NextCursor };
}
