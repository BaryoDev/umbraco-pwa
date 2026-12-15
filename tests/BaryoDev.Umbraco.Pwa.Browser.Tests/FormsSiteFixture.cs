namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// The same live site with the forms queue switched on. A second site rather than a change to the
/// shared one, so every other browser test keeps running against the scripts it always has.
/// </summary>
public class FormsSiteFixture : LiveSiteFixture
{
    // The headless shell has no Background Sync ("Background Sync is disabled."); full Chromium
    // in headless mode has it.
    protected override string? BrowserChannel => "chromium";

    protected override void ConfigureSite(IDictionary<string, string?> environment)
    {
        environment["BaryoDev__Pwa__FormSync__Enabled"] = "true";
        environment["BaryoDev__Pwa__FormSync__FormIds__0"] = "contact";
        environment["BaryoDev__Pwa__FormSync__FormIds__1"] = "upload";
        environment["BaryoDev__Pwa__FormSync__FormIds__2"] = "captcha";
        environment["BaryoDev__Pwa__FormSync__FormIds__3"] = "buttons";
        environment["BaryoDev__Pwa__FormSync__FormIds__4"] = "private";
        environment["BaryoDev__Pwa__FormSync__FormIds__5"] = "validated";
        environment["BaryoDev__Pwa__FormSync__FormIds__6"] = "outside";
        // Every test shares one address, so the default budget would run out mid-suite.
        environment["BaryoDev__Pwa__FormSync__MaxRequestsPerMinute"] = "0";
    }
}

// Alone, after the other collections: two Umbraco sites and two browsers at once starve a CI runner,
// and the shared site's tests then time out.
[CollectionDefinition(Name, DisableParallelization = true)]
public class FormsSiteCollection : ICollectionFixture<FormsSiteFixture>
{
    public const string Name = "forms-site";
}
