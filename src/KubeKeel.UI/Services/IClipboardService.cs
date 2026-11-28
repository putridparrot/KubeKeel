namespace KubeKeel.Services;

public interface IClipboardService
{
    Task ToClipboardAsync(string value);
}