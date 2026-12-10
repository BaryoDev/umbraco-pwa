using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// The example install page in <c>tests/TestSite/wwwroot/install.html</c>, which the README tells
/// site owners to copy. It is plain static HTML, so these run it in a real browser rather than
/// reading the markup.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public class InstallPageTests
{
    private const string Page = "/install.html";

    private const string Iphone =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 "
        + "(KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1";

    private const string Android =
        "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) "
        + "Chrome/140.0.0.0 Mobile Safari/537.36";

    private const string Firefox =
        "Mozilla/5.0 (X11; Linux x86_64; rv:130.0) Gecko/20100101 Firefox/130.0";

    private readonly LiveSiteFixture _site;

    public InstallPageTests(LiveSiteFixture site) => _site = site;

    [Fact]
    public async Task Under_an_iphone_the_share_steps_show_and_the_install_button_does_not()
    {
        var page = await OpenAsync(Iphone);

        (await page.Locator("#ios").IsVisibleAsync()).ShouldBeTrue();
        (await page.Locator("#ios").InnerTextAsync()).ShouldContain("Add to Home Screen");
        (await page.Locator("#install-button").IsVisibleAsync()).ShouldBeFalse();
        (await page.Locator("#chromium").IsVisibleAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task In_chromium_the_chromium_steps_show_and_the_ios_steps_do_not()
    {
        var page = await OpenAsync(userAgent: null);

        (await page.Locator("#chromium").IsVisibleAsync()).ShouldBeTrue();
        (await page.Locator("#chromium-manual").IsVisibleAsync()).ShouldBeTrue();
        (await page.Locator("#ios").IsVisibleAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task The_install_button_stays_disabled_until_the_browser_offers_to_install()
    {
        var page = await OpenAsync(Android);

        (await page.Locator("#install-button").IsDisabledAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task When_the_browser_offers_to_install_the_button_works_and_prompts_once()
    {
        var page = await OpenAsync(Android);

        var prevented = await page.EvaluateAsync<bool>(
            """
            () => {
              window.promptCalls = 0;
              const event = new Event('beforeinstallprompt', { cancelable: true });
              event.prompt = () => { window.promptCalls++; return Promise.resolve(); };
              event.userChoice = Promise.resolve({ outcome: 'accepted' });
              window.dispatchEvent(event);
              return event.defaultPrevented;
            }
            """);
        prevented.ShouldBeTrue();

        var button = page.Locator("#install-button");
        (await button.IsEnabledAsync()).ShouldBeTrue();
        (await page.Locator("#chromium-manual").IsVisibleAsync()).ShouldBeFalse();

        await button.ClickAsync();
        (await page.EvaluateAsync<int>("() => window.promptCalls")).ShouldBe(1);

        (await button.IsDisabledAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_browser_that_cannot_install_is_told_so()
    {
        var page = await OpenAsync(Firefox);

        (await page.Locator("#unsupported").IsVisibleAsync()).ShouldBeTrue();
        (await page.Locator("#install-button").IsVisibleAsync()).ShouldBeFalse();
        (await page.Locator("#ios").IsVisibleAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task An_installed_app_is_told_it_is_already_installed()
    {
        var page = await OpenAsync(
            Iphone, "Object.defineProperty(navigator, 'standalone', { value: true });");

        (await page.Locator("#installed").IsVisibleAsync()).ShouldBeTrue();
        (await page.Locator("#ios").IsVisibleAsync()).ShouldBeFalse();
    }

    private async Task<IPage> OpenAsync(string? userAgent, string? initScript = null)
    {
        _site.EnableNetwork();
        var context = await _site.Browser.NewContextAsync(new()
        {
            BaseURL = _site.BaseUrl,
            UserAgent = userAgent,
            ServiceWorkers = ServiceWorkerPolicy.Block,
        });
        if (initScript is not null) await context.AddInitScriptAsync(initScript);

        var page = await context.NewPageAsync();
        var response = await page.GotoAsync(Page);
        response.ShouldNotBeNull();
        response!.Ok.ShouldBeTrue("the test site did not serve " + Page);
        return page;
    }
}
