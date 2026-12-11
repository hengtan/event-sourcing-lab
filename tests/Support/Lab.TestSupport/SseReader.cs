using System.Net;
using System.Net.Http.Headers;

namespace Lab.TestSupport;

public sealed record SseMessage(string? Id, string? Event, string Data, string? Comment)
{
    public bool IsComment => Comment is not null;
}

public sealed class SseReader : IDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly StreamReader? _reader;

    private SseReader(HttpResponseMessage response, StreamReader? reader)
    {
        _response = response;
        _reader = reader;
    }

    public HttpStatusCode Status => _response.StatusCode;

    public HttpResponseMessage Response => _response;

    public static async Task<SseReader> OpenAsync(HttpClient client, string url, string? token = null, string? lastEventId = null, Action<HttpRequestMessage>? configure = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (lastEventId is not null)
        {
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        configure?.Invoke(request);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return new SseReader(response, null);
        }

        return new SseReader(response, new StreamReader(await response.Content.ReadAsStreamAsync(ct)));
    }

    public async Task<SseMessage> NextAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        string? id = null;
        string? name = null;
        var data = new List<string>();
        while (true)
        {
            var line = await ReadLineAsync(cts.Token) ?? throw new EndOfStreamException("The stream ended.");
            if (line.Length == 0)
            {
                if (name is not null || data.Count > 0)
                {
                    return new SseMessage(id, name, string.Join('\n', data), null);
                }

                continue;
            }

            if (line.StartsWith(':'))
            {
                return new SseMessage(null, null, "", line[1..].TrimStart());
            }

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
            switch (field)
            {
                case "id": id = value; break;
                case "event": name = value; break;
                case "data": data.Add(value); break;
            }
        }
    }

    public async Task<SseMessage> NextEventAsync(TimeSpan? timeout = null)
    {
        while (true)
        {
            var message = await NextAsync(timeout);
            if (!message.IsComment)
            {
                return message;
            }
        }
    }

    public async Task<bool> EndedAsync(TimeSpan? timeout = null)
    {
        try
        {
            while (true)
            {
                await NextAsync(timeout);
            }
        }
        catch (EndOfStreamException)
        {
            return true;
        }
    }

    private async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        if (_reader is null)
        {
            var body = await _response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"The stream never opened: {(int)_response.StatusCode} {_response.StatusCode} {body}");
        }

        return await _reader.ReadLineAsync(ct);
    }

    public void Dispose()
    {
        _reader?.Dispose();
        _response.Dispose();
    }
}
