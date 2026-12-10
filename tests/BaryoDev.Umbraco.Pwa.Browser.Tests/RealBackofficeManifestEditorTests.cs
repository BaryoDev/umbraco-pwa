using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// The manifest editor inside the real backoffice, with the real uui components, which the stub
/// page used by the other dashboard tests cannot prove.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public class RealBackofficeManifestEditorTests
{
    private const int Wait = 60000;

    private readonly LiveSiteFixture _site;

    public RealBackofficeManifestEditorTests(LiveSiteFixture site) => _site = site;

    [Fact]
    public async Task An_administrator_can_rename_the_app_from_the_dashboard_and_reset_it()
    {
        var page = await _site.NewSecurePageAsync();
        await page.GotoAsync("/umbraco/login");
        await page.FillAsync("input[name=username]", "test@example.com");
        await page.FillAsync("input[name=password]", "LocalOnly-ChangeMe-1234!");
        await page.Keyboard.PressAsync("Enter");
        await page.WaitForURLAsync(u => u.Contains("/umbraco/section/"), new() { Timeout = Wait });

        await page.GotoAsync("/umbraco/section/settings");
        await page.Locator("uui-tab:has-text('PWA')").First
            .ClickAsync(new() { Timeout = Wait });
        await page.WaitForURLAsync(u => u.Contains("/dashboard/pwa"), new() { Timeout = Wait });

        var manifest = page.Locator("baryodev-pwa-manifest");
        await manifest.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = Wait });
        var nameField = manifest.Locator("uui-input#pwa-m-name");
        await nameField.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = Wait });
        var save = manifest.Locator("#pwa-m-save");
        await save.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = Wait });

        (await page.EvaluateAsync<bool>("() => customElements.get('uui-input') !== undefined")).ShouldBeTrue();
        (await nameField.EvaluateAsync<bool>("el => el.constructor === customElements.get('uui-input')"))
            .ShouldBeTrue();

        var original = await ManifestNameAsync(page);
        var renamed = "Renamed by browser test";

        try
        {
            var inner = nameField.Locator("input");
            await inner.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = Wait });
            await inner.FillAsync(renamed);
            await save.ClickAsync();

            await manifest.Locator("[role=status]:has-text('Saved.')")
                .WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = Wait });

            (await ManifestNameAsync(page)).ShouldBe(renamed);

            var dir = Environment.GetEnvironmentVariable("PWA_SCREENSHOT_DIR");
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                await page.ScreenshotAsync(new()
                {
                    Path = Path.Combine(dir, "pwa-dashboard-manifest.png"),
                    FullPage = true,
                });
            }
        }
        finally
        {
            await ResetAsync(page, manifest);
            (await ManifestNameAsync(page)).ShouldBe(original);
        }
    }

    private static async Task ResetAsync(IPage page, ILocator manifest)
    {
        var reset = manifest.Locator("#pwa-m-reset");
        if (await reset.CountAsync() > 0)
        {
            await reset.ClickAsync(new() { Timeout = Wait });
            await manifest.Locator("#pwa-m-reset-yes").ClickAsync(new() { Timeout = Wait });
            await manifest.Locator("[role=status]:has-text('Reset.')")
                .WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = Wait });
            return;
        }

        // The editor never rendered: the page's own token is the only way left to clean up.
        await page.EvaluateAsync(@"async () => {
            const { UmbContextConsumer } = await import('@umbraco-cms/backoffice/context-api');
            const { UMB_AUTH_CONTEXT } = await import('@umbraco-cms/backoffice/auth');
            const consumer = new UmbContextConsumer(document.body, UMB_AUTH_CONTEXT);
            const auth = consumer.asPromise();
            consumer.request();
            const token = await (await auth).getLatestToken();
            await fetch('/umbraco/management/api/v1/baryodev/pwa/settings', {
                method: 'DELETE',
                headers: { Authorization: 'Bearer ' + token },
            });
        }");
    }

    private static async Task<string?> ManifestNameAsync(IPage page)
    {
        var json = await page.EvaluateAsync<string>(
            "async () => await (await fetch('/manifest.webmanifest', { cache: 'no-store' })).text()");
        return System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("name").GetString();
    }
}
