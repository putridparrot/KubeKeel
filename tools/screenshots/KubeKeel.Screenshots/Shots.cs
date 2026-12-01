using System.Text.Json;

namespace KubeKeel.Screenshots;

/// <summary>
/// One picture: the page to open, what to do there (pick a row, type a filter), and how long to let it settle. Saved
/// as webp at <see cref="Viewport"/> ×2 unless <paramref name="Size"/> says otherwise.
/// </summary>
internal sealed record Shot(string Name, string Path, Func<Page, Task> Setup, int Settle = 1500, ShotSize? Size = null)
{
    public ShotSize Output => Size ?? ShotSize.Default;
}

/// <summary>The page size in CSS pixels, the scale it's saved at, and the image format.</summary>
internal sealed record ShotSize(int Width, int Height, double Scale, string Format)
{
    public static readonly ShotSize Default = new(Viewport.Width, Viewport.Height, 2, "webp");

    // link previews (og:image): 1200×630 PNG, the size and format social sites expect; a 1600×840 page scaled down
    public static readonly ShotSize Social = new(1600, 840, 0.75, "png");
}

internal static class Shots
{
    private static Task Overview(Page p) => p.WaitForAsync("document.querySelector('.ov h4')", "the overview");

    public static readonly Shot[] All =
    [
        new("overview", "/overview", Overview, Settle: 2500),
        new("social", "/overview", Overview, Settle: 2500, Size: ShotSize.Social),
        new("deployments", "/r/apps/v1/deployments", p => p.PickRowAsync("storefront")),
        new("pod", "/r/core/v1/pods", p => p.PickRowAsync("checkout-")),
        new("service-diagnosis", "/r/core/v1/services", p => p.PickRowAsync("recommendations")),
        new("secret", "/r/core/v1/secrets", p => p.PickRowAsync("payments-keys")),
        new("logs", "/logs", async p =>
        {
            await p.TypeAsync(".logs-head fluent-search", "checkout");
            await Task.Delay(6000); // a few seconds of lines from both pods
        }),
        new("helm", "/helm", p => p.PickRowAsync("status-page")),
        new("search", "/search", async p =>
        {
            await p.TypeAsync(".search-toolbar fluent-search", "store");
            await Task.Delay(1500);
        }),

        // Insights: the image that can't be pulled, opened, with the values behind the finding
        new("insights", "/insights?q=kubekeel-demo", async p =>
        {
            await p.WaitForAsync("document.querySelector('.in-group-head')", "the scan");
            await p.ClickAsync(".in-group-head", "Image can't be pulled");
            await p.ClickAsync(".in-link", "why?");
        }, Settle: 1200),

        // a one-click fix: what it'll change, before anything is
        new("insight-fix", "/insights?q=kubekeel-demo", async p =>
        {
            await p.WaitForAsync("document.querySelector('.in-group-head')", "the scan");
            await p.ClickAsync(".in-group-head", "No memory limit");
            await p.ClickAsync(".in-fix-button", "Fix…");
            await p.WaitForAsync("document.querySelector('.fix-dialog .fix-preview')", "the fix dialog");
        }),

        // Helm's "why it failed": the release the run script breaks on purpose
        new("helm-why", "/helm", async p =>
        {
            await p.PickRowAsync("orders-api");
            await p.WaitForAsync("document.querySelector('.hd-headline')", "the diagnosis");
            await Task.Delay(2000);
        }),

        // runtime diagnostics on a pod (before connecting: the recipes, and what they'd add)
        new("diagnostics", "/r/core/v1/pods", async p =>
        {
            await p.PickRowAsync("checkout-");
            await p.ClickAsync("fluent-tab", "Diagnostics");
            await p.WaitForAsync("document.querySelector('.diag')", "the Diagnostics tab");
        }),

        // the change log (made-up entries, see Program.cs: never your own)
        new("changes", "/changes", async p =>
        {
            await p.WaitForAsync("document.querySelector('.ch-table tbody tr')", "the change log");
            await p.ClickAsync(".ch-table tbody tr", "orders-worker");
        }),

        // live events, warnings by default
        new("events", "/events", p => p.WaitForAsync("document.querySelector('.content tbody tr, .content tr td')", "the events"), Settle: 2000),

        // a forward to the storefront Service, then the page that lists it
        new("port-forwards", "/r/core/v1/services", async p =>
        {
            await p.PickRowAsync("storefront");
            await p.ClickAsync(".drawer-actions fluent-button", "Port forward");
            await p.WaitForAsync("document.querySelector('.action-dialog')", "the port-forward dialog");
            await p.ClickAsync(".action-dialog fluent-button", "Start");
            await p.WaitForAsync("(document.querySelector('.action-dialog')?.textContent || '').includes('Forwarding')", "the forward to start");
            await p.OpenAsync("/port-forwards");
            await p.WaitForAsync("document.querySelector('.content table')", "the forwards list");
        }),

        // Settings: a page of its own now, on its Privacy section (secrets that hide again, the clipboard cleared)
        new("settings", "/settings?section=privacy", p => p.WaitForAsync("document.querySelector('.st-content .setting')", "the settings"), Settle: 1200),

        // the namespace as a graph: what sends traffic where, and what runs it
        new("map", "/map", p => p.WaitForAsync("document.querySelectorAll('.rm-box').length > 3", "the map"), Settle: 2000),

        // who can do what in the namespace (RBAC), from its Roles and bindings
        new("access", "/access", p => p.WaitForAsync("document.querySelector('.ac-table tbody tr')", "the access table"), Settle: 1500),

        // a Secret's YAML with its values masked (and kubectl's last-applied copy of them)
        new("secret-yaml", "/r/core/v1/secrets", async p =>
        {
            await p.PickRowAsync("payments-keys");
            await p.ClickAsync("fluent-tab", "YAML");
            await p.WaitForAsync("(document.querySelector('.yaml-tab .monaco-editor')?.textContent || '').includes('••••••')", "the masked YAML");
        }, Settle: 1500),

        // a template's values asked for before it's inserted
        new("templates", "/apply?template=deployment", p => p.WaitForAsync("document.querySelector('.action-dialog fluent-text-field')", "the template form"), Settle: 2500),
    ];
}

/// <summary>The app page in the browser, with the few things the shots need.</summary>
internal sealed class Page(Cdp cdp, string baseUrl)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>Loads the page fresh and waits for the app to be up and its lists loaded.</summary>
    public async Task OpenAsync(string path)
    {
        await cdp.SendAsync("Page.navigate", new { url = baseUrl + path });
        await Task.Delay(500);
        await cdp.WaitForAsync("document.readyState === 'complete' && document.querySelector('.kp-header')", Wait, "the app to start");
        await cdp.WaitForAsync("!document.querySelector('.content fluent-progress, .resource-page fluent-progress')", Wait, "the page to load");
        await Task.Delay(800);
    }

    public Task WaitForAsync(string condition, string what) => cdp.WaitForAsync(condition, Wait, what);

    public Task EvalAsync(string expression) => cdp.EvalAsync(expression);

    /// <summary>Clicks the first element matching <paramref name="selector"/> whose text contains <paramref name="text"/>.</summary>
    public async Task ClickAsync(string selector, string text)
    {
        var find = $"[...document.querySelectorAll({JsonSerializer.Serialize(selector)})].find(e => e.textContent.includes({JsonSerializer.Serialize(text)}))";
        await cdp.WaitForAsync(find, Wait, $"{selector} with '{text}'");
        await cdp.EvalAsync($"{find}.click()");
        await Task.Delay(600);
    }

    /// <summary>Clicks the first grid row containing <paramref name="text"/> and waits for its details panel.</summary>
    public async Task PickRowAsync(string text)
    {
        // FluentDataGrid renders a <table>: body rows are <tr> with <td> cells (the header row has <th>)
        var find = $$"""
            [...document.querySelectorAll('.content tr')].find(r => !r.querySelector('th') && r.textContent.includes({{JsonSerializer.Serialize(text)}}))
            """;
        await cdp.WaitForAsync(find, Wait, $"a row with '{text}'");
        await cdp.EvalAsync($$"""
            (() => {
                const row = {{find}};
                const cell = [...row.querySelectorAll('td')].find(c => c.textContent.includes({{JsonSerializer.Serialize(text)}})) || row;
                cell.click();
            })()
            """);
        await cdp.WaitForAsync("document.querySelector('.drawer .drawer-name, .helm-details-header')", Wait, "the details panel");
        await Task.Delay(1200); // its sections load after it opens
    }

    /// <summary>Types into a search box (as if from the keyboard) and presses Enter.</summary>
    public async Task TypeAsync(string selector, string text)
    {
        await cdp.WaitForAsync($"document.querySelector({JsonSerializer.Serialize(selector)})", Wait, selector);
        await cdp.EvalAsync($"document.querySelector({JsonSerializer.Serialize(selector)}).focus()");
        await cdp.SendAsync("Input.insertText", new { text });
        foreach (var type in new[] { "keyDown", "keyUp" })
        {
            await cdp.SendAsync("Input.dispatchKeyEvent", new { type, key = "Enter", code = "Enter", windowsVirtualKeyCode = 13 });
        }
    }

    public async Task SaveAsync(string file, ShotSize size)
    {
        // nothing focused or hovered: no focus rings or tooltips in the picture
        await cdp.EvalAsync("document.activeElement && document.activeElement.blur && document.activeElement.blur()");
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = size.Width - 1, y = size.Height - 1 });
        var shot = size.Format == "png"
            ? await cdp.SendAsync("Page.captureScreenshot", new { format = "png" })
            : await cdp.SendAsync("Page.captureScreenshot", new { format = size.Format, quality = 88 });
        await File.WriteAllBytesAsync(file, Convert.FromBase64String(shot.GetProperty("data").GetString()!));
    }
}
