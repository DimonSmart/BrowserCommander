using BrowserCommander.E2E.Tests.Infrastructure;
using Microsoft.Playwright;
using Xunit;

namespace BrowserCommander.E2E.Tests;

public sealed class KeyboardModifierE2ETests : BrowserCommanderE2ETestBase
{
    public KeyboardModifierE2ETests(BrowserCommanderE2EFixture fixture) : base(fixture) { }

    [E2EFact]
    public Task KeyModifiersAndClipboard_TravelThroughMcpAndSignalRTunnel()
    {
        return ExecuteAsync(nameof(KeyModifiersAndClipboard_TravelThroughMcpAndSignalRTunnel), async session =>
        {
            await session.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
            var page = await session.OpenPageAsync("/keyboard-modifiers.html");
            var authorized = await session.Extension.AuthorizeTabAsync(page);
            Assert.True(authorized.Ok, authorized.Error);
            var pageId = (await session.WaitForSingleAuthorizedPageAsync()).PageId;

            async Task<BrowserCommander.Contracts.BrowserAutomationResult> Call(string tool, string? selector = null,
                string? key = null, string[]? modifiers = null, string? text = null)
            {
                var arguments = new Dictionary<string, object?> { ["pageId"] = pageId };
                if (selector != null) arguments["selector"] = selector;
                if (key != null) arguments["key"] = key;
                if (modifiers != null) arguments["modifiers"] = modifiers;
                if (text != null) arguments["text"] = text;
                return await session.Mcp.CallBrowserResultAsync(tool, arguments);
            }

            // New clicks emit trusted browser events, not synthetic DOM clicks.
            foreach (var (modifiers, expected) in new (string[], string)[]
            {
                (["Control"], "ctrl"), (["Shift"], "shift"), (["Control", "Shift"], "ctrl && x.shift"),
                (["Meta"], "meta"), (["Alt"], "alt")
            })
            {
                var click = await Call("locator_click", "#one", modifiers: modifiers);
                Assert.True(click.Success, click.Error);
                var actual = await page.EvaluateAsync<bool>(expected == "ctrl && x.shift"
                    ? "(() => { const x = window.observed.clicks.at(-1); return x.ctrl && x.shift && x.trusted; })()"
                    : $"(() => {{ const x = window.observed.clicks.at(-1); return x.{expected} && x.trusted; }})()");
                Assert.True(actual, string.Join("+", modifiers));
            }

            var ordinaryClick = await Call("locator_click", "#two");
            Assert.True(ordinaryClick.Success);
            Assert.True(await page.EvaluateAsync<bool>(
                "(() => { const x = window.observed.clicks.at(-1); return !x.ctrl && !x.shift && !x.alt && !x.meta; })()"));

            foreach (var key in new[] { "Space", "Control+Space", "Shift+ArrowDown", "Control+Shift+Z", "Shift+Tab" })
            {
                var press = await Call("locator_press", "#press-target", key);
                Assert.True(press.Success, key + ": " + press.Error);
            }

            Assert.True(await page.EvaluateAsync<bool>(
                "window.observed.keys.some(x => x.type === 'keydown' && x.key === ' ' && x.ctrl)"));
            Assert.True(await page.EvaluateAsync<bool>(
                "window.observed.keys.some(x => x.type === 'keydown' && x.key === 'ArrowDown' && x.shift)"));

            Assert.True((await Call("page_press", key: "Escape")).Success);
            Assert.True(await page.EvaluateAsync<bool>(
                "window.observed.keys.some(x => x.type === 'keydown' && x.key === 'Escape')"));

            // The read is from the actual clipboard, not DOM text or app state.
            Assert.True((await Call("locator_press", "#copy-source", "Control+A")).Success);
            Assert.True((await Call("locator_press", "#copy-source", "Control+C")).Success);
            var read = await Call("clipboard_read_text");
            Assert.True(read.Success, read.Error);
            Assert.Equal("BrowserCommander clipboard example", read.Text);
            Assert.True((await Call("locator_press", "#paste-target", "Control+V")).Success);
            Assert.Equal("BrowserCommander clipboard example", await page.InputValueAsync("#paste-target"));

            var write = await Call("clipboard_write_text", text: "new clipboard value");
            Assert.True(write.Success, write.Error);
            Assert.Equal("new clipboard value", (await Call("clipboard_read_text")).Text);

            var invalid = await Call("locator_press", "#press-target", "Control+NoSuchKey");
            Assert.False(invalid.Success);
            Assert.Equal("unsupported_action", invalid.ErrorCode);
            var next = await Call("locator_press", "#press-target", "a");
            Assert.True(next.Success);
            Assert.True(await page.EvaluateAsync<bool>(
                "window.observed.keys.some(x => x.type === 'keydown' && x.key === 'a' && !x.ctrl && !x.shift)"));

            var drag = await session.Mcp.CallBrowserResultAsync("locator_drag_to",
                new Dictionary<string, object?>
                {
                    ["pageId"] = pageId,
                    ["sourceSelector"] = "#drag-source",
                    ["targetSelector"] = "#drop-target",
                    ["modifiers"] = new[] { "Control" },
                    ["moveSteps"] = 2
                });
            Assert.True(drag.Success, drag.Error);
            Assert.True(await page.EvaluateAsync<bool>(
                "window.observed.mouse.some(x => x.type === 'mousedown' && x.ctrl)"));
        });
    }
}
