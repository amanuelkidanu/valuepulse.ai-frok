namespace ValuePulse.Backend.API.Services;

/// <summary>
/// Builds SQL LIKE / ILIKE patterns from text a person typed, so that %, _ and \ in it are plain characters.
/// Use with the escape character <see cref="EscapeChar"/>: <c>EF.Functions.ILike(col, LikePattern.Contains(q), LikePattern.EscapeChar)</c>.
/// </summary>
public static class LikePattern
{
    /// <summary>The escape character to pass as the third argument of ILike / Like.</summary>
    public const string EscapeChar = "\\";

    /// <summary>Escapes backslash, % and _ so the text matches itself.</summary>
    public static string Escape(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>"contains" pattern for the trimmed text.</summary>
    public static string Contains(string s) => "%" + Escape(s.Trim()) + "%";
}
