using Microsoft.JSInterop;

namespace KubeKeel.Services;

/// <summary>
/// Host-agnostic clipboard access through the web view (see wwwroot/KubeKeel.js).
/// </summary>
public class ClipboardService(IJSRuntime jsRuntime) : IClipboardService
{
    public async Task ToClipboardAsync(string value)
    {
        await jsRuntime.InvokeVoidAsync("KubeKeel.copyText", value);
    }
}
