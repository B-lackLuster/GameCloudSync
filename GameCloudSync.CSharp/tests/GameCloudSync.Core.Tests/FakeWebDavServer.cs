using System.Collections.Concurrent;
using System.Net;
using GameCloudSync.Core.Services;

namespace GameCloudSync.Core.Tests;

internal sealed record DavRequest(string Method, string Path, string? Destination, string? Overwrite);

/// <summary>In-memory WebDAV endpoint: records every request and answers like a cooperative server.</summary>
internal sealed class FakeWebDavServer
{
    public FakeWebDavServer()
    {
        // MoveUnsupported is remembered per server URL, so every fake server gets its own host.
        Url = $"https://dav-{Guid.NewGuid():N}.test/dav";
    }

    public string Url { get; }
    public ConcurrentQueue<DavRequest> Requests { get; } = new();

    /// <summary>Optional override; return null to fall back to the default answer.</summary>
    public Func<HttpRequestMessage, Task<HttpResponseMessage?>>? Respond { get; set; }

    public IEnumerable<DavRequest> Puts => Requests.Where(r => r.Method == "PUT");

    public static HttpResponseMessage Listing(params string[] paths)
    {
        var entries = paths.Select(path => $"""
            <d:response><d:href>{path}</d:href><d:propstat>
              <d:prop><d:resourcetype>{(path.EndsWith('/') ? "<d:collection/>" : "")}</d:resourcetype></d:prop>
              <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
            """);
        return new HttpResponseMessage((HttpStatusCode)207)
        {
            Content = new StringContent($"<d:multistatus xmlns:d=\"DAV:\">{string.Concat(entries)}</d:multistatus>")
        };
    }

    public BackupService CreateBackupService(string? snapshotRoot = null, SyncBaselineStore? baselines = null) =>
        new((url, password) => new WebDavClient(url, "", password, messageHandler: new Handler(this)), snapshotRoot, baselines);

    public CloudConfigService CreateCloudConfigService() =>
        new((url, password) => new WebDavClient(url, "", password, messageHandler: new Handler(this), retryDelay: TimeSpan.Zero));

    private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        var destination = Header("Destination") is { } d ? Uri.UnescapeDataString(new Uri(d).AbsolutePath) : null;
        Requests.Enqueue(new DavRequest(request.Method.Method, Uri.UnescapeDataString(request.RequestUri!.AbsolutePath),
            destination, Header("Overwrite")));
        if (request.Content is not null)
            await request.Content.ReadAsByteArrayAsync(ct);
        if (Respond is not null && await Respond(request) is { } custom)
            return custom;
        return request.Method.Method switch
        {
            "PROPFIND" => new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent("<d:multistatus xmlns:d=\"DAV:\"></d:multistatus>")
            },
            "MKCOL" or "PUT" or "MOVE" => new HttpResponseMessage(HttpStatusCode.Created),
            "DELETE" => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
        };
    }

    private sealed class Handler(FakeWebDavServer server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            server.HandleAsync(request, ct);
    }
}
