using Microsoft.JSInterop;

namespace KubePilot.Services;

/// <summary>
/// Host-agnostic clipboard access through the web view (see wwwroot/kubepilot.js).
/// </summary>
public class ClipboardService(IJSRuntime jsRuntime) : IClipboardService
{
    public async Task ToClipboardAsync(string value)
    {
        await jsRuntime.InvokeVoidAsync("kubePilot.copyText", value);
    }
}
