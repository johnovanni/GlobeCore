using System.Net;

namespace GlobeCore.Feeds;

/// <summary>Serves canned responses by URL prefix (longest wins; 404 otherwise). For tests and offline runs.</summary>
public sealed class SampleHttpHandler : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Func<byte[]>> _map = new(StringComparer.Ordinal);
    private readonly List<string> _requests = [];

    public IReadOnlyList<string> Requests { get { lock (_gate) return _requests.ToArray(); } }

    public void Map(string urlPrefix, string filePath)
    {
        lock (_gate) _map[urlPrefix] = () => File.ReadAllBytes(filePath);
    }

    public void MapText(string urlPrefix, string body)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        lock (_gate) _map[urlPrefix] = () => bytes;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri?.ToString() ?? "";
        Func<byte[]>? source = null;
        lock (_gate)
        {
            _requests.Add(url);
            var best = -1;
            foreach (var (prefix, f) in _map)
                if (url.StartsWith(prefix, StringComparison.Ordinal) && prefix.Length > best)
                { best = prefix.Length; source = f; }
        }
        if (source is null)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        try
        {
            var bytes = source();
            if (request.Headers.Range?.Ranges.FirstOrDefault() is { } range)
            {
                // A range request is answered with 206 and that slice, like a real server (end clamped to the file; past the end is 416).
                var from = range.From ?? Math.Max(0, bytes.Length - (range.To ?? 0));
                var to = range.From is null ? bytes.Length - 1 : Math.Min(range.To ?? bytes.Length - 1, bytes.Length - 1);
                if (from > to)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { RequestMessage = request });
                var part = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(bytes, (int)from, (int)(to - from + 1)),
                    RequestMessage = request,
                };
                part.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, bytes.Length);
                return Task.FromResult(part);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes),
                RequestMessage = request,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Task.FromException<HttpResponseMessage>(new HttpRequestException(e.Message, e));
        }
    }
}
