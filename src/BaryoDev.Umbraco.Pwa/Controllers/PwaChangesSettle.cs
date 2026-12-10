namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// How old a publish row must be before the changes endpoint reads it. Covers the delay between
/// a publish being stamped and committed and the URL cache catching up. Not an option: tests
/// change it, sites do not.
/// </summary>
internal sealed class PwaChangesSettle
{
    public TimeSpan Window { get; set; } = TimeSpan.FromSeconds(5);
}
