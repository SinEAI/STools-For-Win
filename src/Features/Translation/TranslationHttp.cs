using STools.Contracts;
using System;
using System.Net;
using System.Net.Http;
using System.Threading;

namespace STools.Features.Translation;
internal static class TranslationHttp
{
    private static readonly HttpClient Client=new(new HttpClientHandler{AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate,UseCookies=true,CookieContainer=new CookieContainer()}){Timeout=Timeout.InfiniteTimeSpan};
    internal static readonly AsyncLocal<HttpClient> TestClient = new();
    public static (string Body,Uri Uri) Send(HttpRequestMessage request,TimeSpan timeout)
    {
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(TranslationEnvironment.Cancellation);cancellation.CancelAfter(timeout);
        using var response=(TestClient.Value??Client).Send(request,HttpCompletionOption.ResponseHeadersRead,cancellation.Token);
        response.EnsureSuccessStatusCode();
        return (HttpResponseBody.ReadTextAsync(response.Content, 16 * 1024 * 1024, cancellation.Token).GetAwaiter().GetResult(),response.RequestMessage.RequestUri);
    }
}
