namespace SVL.Avalonia.Services;

public interface IAndroidSmapiPreparation
{
    Task<string> InspectAsync(CancellationToken token);
    Task<string?> PrepareAsync(CancellationToken token);
}

public static class PlatformAndroidSmapi
{
    public const string ReleaseUrl = "https://github.com/NRTnarathip/SMAPI-Android-1.6/releases";
    public static IAndroidSmapiPreparation? Current { get; set; }
}
