namespace STools.Ai;

/// <summary>
/// Shared browser identity for Bing's web endpoints.
/// Bing rejects requests that advertise the Edge token (Edg/...) with HTTP 403,
/// so use a plain Chrome User-Agent for both the screen translator and inline translation.
/// </summary>
public static class BingBrowser
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36";
}
