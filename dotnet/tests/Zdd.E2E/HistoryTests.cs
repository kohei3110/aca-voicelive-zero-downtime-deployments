using Microsoft.Playwright;
using Xunit;

namespace Zdd.E2E;

[Collection("browser")]
public sealed class HistoryTests(BrowserFixture fx)
{
    [Fact]
    public async Task History_displays_saved_items_and_loads_older_items()
    {
        await using var page = await ZddPage.OpenAsync(fx);
        await page.Page.RouteAsync("**/api/conversations**", async route =>
        {
            var url = route.Request.Url;
            var body = url.Contains("/history?before=")
                ? """{"items":[{"seq":1,"role":"user","text":"前の発話","timestamp":"2026-01-01T00:00:00Z"}],"nextBefore":null}"""
                : url.Contains("/history")
                    ? """{"items":[{"seq":2,"role":"assistant","text":"<script>unsafe</script>","timestamp":"2026-01-01T00:01:00Z"}],"nextBefore":2}"""
                    : """{"conversations":[{"conversationId":"c-old","updatedAt":"2026-01-01T00:01:00Z"}]}""";
            await route.FulfillAsync(new RouteFulfillOptions { Status = 200, ContentType = "application/json", Body = body });
        });

        await page.Page.GetByTestId("token").FillAsync("demo");
        await page.Page.GetByTestId("history-refresh").ClickAsync();
        await page.Page.Locator("[data-conversation-id='c-old']").ClickAsync();
        await page.Page.GetByTestId("saved-transcript").GetByText("<script>unsafe</script>").WaitForAsync();
        Assert.Equal(0, await page.Page.GetByTestId("saved-transcript").Locator("script").CountAsync());
        Assert.True(await page.Page.GetByTestId("history-resume").IsEnabledAsync());
        await page.Page.GetByTestId("history-older").ClickAsync();
        await page.Page.GetByTestId("saved-transcript").GetByText("前の発話").WaitForAsync();
        Assert.True(await page.Page.GetByTestId("history-older").IsDisabledAsync());
        var text = await page.Page.GetByTestId("saved-transcript").InnerTextAsync();
        Assert.True(text.IndexOf("前の発話", StringComparison.Ordinal) < text.IndexOf("<script>unsafe</script>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task History_shows_authentication_failures()
    {
        await using var page = await ZddPage.OpenAsync(fx);
        await page.Page.RouteAsync("**/api/conversations", route => route.FulfillAsync(new RouteFulfillOptions { Status = 401 }));
        await page.Page.GetByTestId("history-refresh").ClickAsync();
        await page.Page.GetByTestId("history-message").GetByText("認証に失敗しました", new() { Exact = false }).WaitForAsync();
        Assert.True(await page.Page.GetByTestId("history-resume").IsDisabledAsync());
    }
}
