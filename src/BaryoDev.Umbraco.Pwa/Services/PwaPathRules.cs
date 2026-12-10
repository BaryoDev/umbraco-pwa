namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// The path rules the generated service worker applies, in C#, so the server and the worker agree
/// on what is never cached.
/// </summary>
internal static class PwaPathRules
{
    /// <summary>
    /// The <c>SkipPaths</c> prefixes as the worker holds them: a root-relative entry gets the path
    /// base in front, and everything is lowercased.
    /// </summary>
    public static string[] SkipPrefixes(IEnumerable<string> skipPaths, string pathBase)
    {
        var basePath = pathBase.TrimEnd('/');

        return skipPaths
            .Select(p => (p.StartsWith('/') && !p.StartsWith("//", StringComparison.Ordinal) ? basePath + p : p)
                .ToLowerInvariant())
            .ToArray();
    }

    /// <summary>
    /// Percent-decoded and lowercased, because routing matches case-insensitively after decoding
    /// and a raw comparison would miss <c>/UMBRACO/</c> and <c>/%75mbraco/</c>.
    /// </summary>
    public static string Normalise(string path) => Uri.UnescapeDataString(path).ToLowerInvariant();

    /// <summary>
    /// True when the worker would not cache the path. A prefix ending in a slash also matches the
    /// path without it, which serves the backoffice with no redirect.
    /// </summary>
    public static bool IsSkipped(string path, IEnumerable<string> prefixes)
    {
        var normal = Normalise(path);

        return prefixes.Any(p =>
            normal.StartsWith(p, StringComparison.Ordinal)
            || (p.EndsWith('/') && normal == p[..^1]));
    }
}
