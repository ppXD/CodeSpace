using System.Text.RegularExpressions;

namespace CodeSpace.Messages.Agents;

public static partial class AgentHostTypes
{
    public const string BuiltIn = "builtin";
    public const string Client = "client";
    public const string Cloud = "cloud";

    public static bool IsBuiltIn(string? hostType) => string.Equals(hostType, BuiltIn, StringComparison.Ordinal);

    public static bool IsValidFormat(string? hostType) => hostType is not null && HostTypePattern().IsMatch(hostType);

    public static string NormalizeOrDefault(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return BuiltIn;

        var hostType = raw.Trim();
        if (!IsValidFormat(hostType)) throw new ArgumentException("Invalid agentHostType format.", nameof(raw));
        return hostType;
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostTypePattern();
}
