// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// A minimal S3 server that runs in the test process.<br/>
/// The AWS SDK is directed to it through environment variables, so no request leaves this computer.
/// </summary>
public sealed class S3TestServer : IAsyncDisposable
{
    private const string WriteTestSuffix = "Write.test";
    private static readonly XNamespace Namespace = "http://s3.amazonaws.com/doc/2006-03-01/";

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource cancellation = new();
    private readonly ConcurrentDictionary<(string Bucket, string Key), byte[]> objects = new();
    private readonly ConcurrentQueue<Request> requests = new();
    private readonly Task acceptTask;

    public S3TestServer()
    {
        this.listener.Start();

        // The SDK reads the variables when the first client is created. The files of the user are not read.
        var missingFile = Path.Combine(Path.GetTempPath(), "CrystalData-NoAwsConfiguration");
        Environment.SetEnvironmentVariable("AWS_ENDPOINT_URL_S3", $"http://{this.listener.LocalEndpoint}");
        Environment.SetEnvironmentVariable("AWS_REGION", "us-east-1");
        Environment.SetEnvironmentVariable("AWS_MAX_ATTEMPTS", "1");
        Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "true");
        Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", missingFile);
        Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", missingFile);

        this.acceptTask = Task.Run(this.Accept);
    }

    /// <summary>
    /// Gets or sets the maximum number of items in a response to a list request.
    /// </summary>
    public int PageSize { get; set; } = 1_000;

    /// <summary>
    /// Gets or sets the function that replaces the response to a request.
    /// </summary>
    public Func<Request, Response?>? Intercept { get; set; }

    /// <summary>
    /// Gets the requests received since the last <see cref="Reset"/>, except for the write tests.
    /// </summary>
    public Request[] Requests => this.requests.Where(x => !x.IsWriteTest).ToArray();

    /// <summary>
    /// Gets the write tests received since the last <see cref="Reset"/>.
    /// </summary>
    public Request[] WriteTests => this.requests.Where(x => x.IsWriteTest).ToArray();

    public static Response Error(int statusCode, string code)
        => new(statusCode, new XElement("Error", new XElement("Code", code), new XElement("Message", code), new XElement("RequestId", "1")));

    public void Reset()
    {
        this.PageSize = 1_000;
        this.Intercept = null;
        this.requests.Clear();
    }

    public void Put(string bucket, string key, byte[] data)
        => this.objects[(bucket, key)] = data;

    public byte[]? Get(string bucket, string key)
        => this.objects.TryGetValue((bucket, key), out var data) ? data : null;

    public string[] GetKeys(string bucket)
        => this.objects.Keys.Where(x => x.Bucket == bucket && !x.Key.EndsWith(WriteTestSuffix, StringComparison.Ordinal)).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray();

    public Dictionary<string, byte[]> Copy(string bucket)
        => this.objects.Where(x => x.Key.Bucket == bucket).ToDictionary(x => x.Key.Key, x => x.Value);

    /// <summary>
    /// Replaces the objects of a bucket with a copy.
    /// </summary>
    /// <param name="bucket">The bucket.</param>
    /// <param name="copy">The objects returned by <see cref="Copy(string)"/>.</param>
    public void Restore(string bucket, Dictionary<string, byte[]> copy)
    {
        foreach (var x in this.objects.Keys.Where(x => x.Bucket == bucket))
        {
            this.objects.TryRemove(x, out _);
        }

        foreach (var x in copy)
        {
            this.objects[(bucket, x.Key)] = x.Value;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await this.cancellation.CancelAsync();
        this.listener.Stop();
        await this.acceptTask;
        this.cancellation.Dispose();
    }

    private static byte[] DecodeChunks(byte[] body)
    {// aws-chunked: "Size(hex);chunk-signature=...\r\nData\r\n" ... "0;...\r\nTrailers\r\n\r\n"
        using var decoded = new MemoryStream();
        var span = body.AsSpan();
        while (true)
        {
            var header = span[..span.IndexOf("\r\n"u8)];
            span = span[(header.Length + 2)..];
            var separator = header.IndexOf((byte)';');
            var size = int.Parse(Encoding.ASCII.GetString(separator < 0 ? header : header[..separator]), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (size == 0)
            {
                return decoded.ToArray();
            }

            decoded.Write(span[..size]);
            span = span[(size + 2)..];
        }
    }

    private static Request Parse(string method, string target, Dictionary<string, string> headers, byte[] body)
    {
        var queryPosition = target.IndexOf('?');
        var path = queryPosition < 0 ? target : target[..queryPosition];
        var query = new Dictionary<string, string>();
        if (queryPosition >= 0)
        {
            foreach (var x in target[(queryPosition + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = x.Split('=', 2);
                query[Uri.UnescapeDataString(pair[0])] = pair.Length == 1 ? string.Empty : Uri.UnescapeDataString(pair[1]);
            }
        }

        var bucketEnd = path.IndexOf('/', 1);
        var bucket = bucketEnd < 0 ? path[1..] : path[1..bucketEnd];
        var key = bucketEnd < 0 ? string.Empty : path[(bucketEnd + 1)..];
        if (headers.TryGetValue("x-amz-content-sha256", out var sha256) && sha256.StartsWith("STREAMING-", StringComparison.Ordinal))
        {
            body = DecodeChunks(body);
        }

        return new(method, Uri.UnescapeDataString(bucket), Uri.UnescapeDataString(key), query, headers, body);
    }

    private async Task Accept()
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                var client = await this.listener.AcceptTcpClientAsync(this.cancellation.Token);
                connections.Add(Task.Run(() => this.Serve(client)));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        await Task.WhenAll(connections);
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var connection = new Connection(client.GetStream(), this.cancellation.Token);
                while (await connection.ReadLine() is { Length: > 0 } requestLine)
                {
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (await connection.ReadLine() is { Length: > 0 } line)
                    {
                        var separator = line.IndexOf(':');
                        headers[line[..separator]] = line[(separator + 1)..].Trim();
                    }

                    if (headers.TryGetValue("Expect", out var expect) && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
                    {
                        await connection.Write("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
                    }

                    var length = headers.TryGetValue("Content-Length", out var contentLength) ? int.Parse(contentLength, CultureInfo.InvariantCulture) : 0;
                    var body = await connection.ReadBytes(length);
                    var parts = requestLine.Split(' ');
                    var request = Parse(parts[0], parts[1], headers, body);
                    this.requests.Enqueue(request);

                    var response = this.Intercept?.Invoke(request) ?? this.Process(request);
                    var header = new StringBuilder($"HTTP/1.1 {response.StatusCode} {(HttpStatusCode)response.StatusCode}\r\nx-amz-request-id: 1\r\n");
                    if (response.StatusCode != 204)
                    {
                        header.Append($"Content-Type: {response.ContentType}\r\nContent-Length: {response.Body.Length}\r\n");
                    }

                    await connection.Write([.. Encoding.ASCII.GetBytes(header.Append("\r\n").ToString()), .. response.Body]);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private Response Process(Request request)
    {
        switch (request.Method)
        {
            case "PUT":
                this.Put(request.Bucket, request.Key, request.Body);
                return new(200);

            case "GET" when request.Key.Length == 0:
                return this.List(request);

            case "GET":
                return this.Read(request);

            case "DELETE":
                this.objects.TryRemove((request.Bucket, request.Key), out _);
                return new(204);

            case "POST" when request.Query.ContainsKey("delete"):
                using (var ms = new MemoryStream(request.Body))
                {
                    var keys = XDocument.Load(ms).Descendants().Where(x => x.Name.LocalName == "Key").Select(x => x.Value).ToArray();
                    foreach (var x in keys)
                    {
                        this.objects.TryRemove((request.Bucket, x), out _);
                    }

                    return new(200, new XElement(Namespace + "DeleteResult", keys.Select(x => new XElement(Namespace + "Deleted", new XElement(Namespace + "Key", x)))));
                }

            default:
                return Error(501, "NotImplemented");
        }
    }

    private Response Read(Request request)
    {
        if (this.Get(request.Bucket, request.Key) is not { } data)
        {
            return Error(404, "NoSuchKey");
        }

        if (!request.Headers.TryGetValue("Range", out var range))
        {
            return new(200, data);
        }

        var positions = range["bytes=".Length..].Split('-');
        var start = int.Parse(positions[0], CultureInfo.InvariantCulture);
        if (start >= data.Length)
        {
            return Error(416, "InvalidRange");
        }

        return new(206, data[start..Math.Min(int.Parse(positions[1], CultureInfo.InvariantCulture) + 1, data.Length)]);
    }

    private Response List(Request request)
    {
        var prefix = request.Query.GetValueOrDefault("prefix", string.Empty);
        var delimiter = request.Query.GetValueOrDefault("delimiter", string.Empty);
        var continuation = request.Query.GetValueOrDefault("continuation-token", string.Empty);
        var isEncoded = request.Query.GetValueOrDefault("encoding-type", string.Empty) == "url";

        // Objects and common prefixes are paged together in the order of their names.
        var items = new SortedDictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var x in this.objects.Where(x => x.Key.Bucket == request.Bucket && x.Key.Key.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var key = x.Key.Key;
            var end = delimiter.Length == 0 ? -1 : key.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal);
            if (end >= 0)
            {
                key = key[..(end + delimiter.Length)];
                items[key] = new XElement(Namespace + "CommonPrefixes", new XElement(Namespace + "Prefix", Encode(key)));
            }
            else
            {
                items[key] = new XElement(
                    Namespace + "Contents",
                    new XElement(Namespace + "Key", Encode(key)),
                    new XElement(Namespace + "LastModified", "2026-01-01T00:00:00.000Z"),
                    new XElement(Namespace + "Size", x.Value.Length));
            }
        }

        var remaining = items.Where(x => string.CompareOrdinal(x.Key, continuation) > 0).ToArray();
        var page = remaining.Take(this.PageSize).ToArray();
        return new(200, new XElement(
            Namespace + "ListBucketResult",
            new XElement(Namespace + "Name", request.Bucket),
            new XElement(Namespace + "Prefix", Encode(prefix)),
            new XElement(Namespace + "KeyCount", page.Length),
            new XElement(Namespace + "MaxKeys", this.PageSize),
            isEncoded ? new XElement(Namespace + "EncodingType", "url") : null,
            new XElement(Namespace + "IsTruncated", page.Length < remaining.Length),
            page.Length < remaining.Length ? new XElement(Namespace + "NextContinuationToken", page[^1].Key) : null,
            page.Select(x => x.Value)));

        string Encode(string key)
            => isEncoded ? Uri.EscapeDataString(key) : key;
    }

    public sealed record Request(string Method, string Bucket, string Key, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers, byte[] Body)
    {
        public bool IsWriteTest => this.Method == "PUT" && this.Key.EndsWith(WriteTestSuffix, StringComparison.Ordinal);
    }

    public sealed record Response(int StatusCode, byte[] Body, string ContentType = "application/octet-stream")
    {
        public Response(int statusCode)
            : this(statusCode, [])
        {
        }

        public Response(int statusCode, XElement body)
            : this(statusCode, Encoding.UTF8.GetBytes(body.ToString(SaveOptions.DisableFormatting)), "application/xml")
        {
        }
    }

    private sealed class Connection(NetworkStream stream, CancellationToken cancellationToken)
    {
        private readonly byte[] buffer = new byte[1024 * 16];
        private int position;
        private int length;

        public async Task<string?> ReadLine()
        {
            var line = new StringBuilder();
            while (true)
            {
                if (this.position == this.length && !await this.Fill())
                {
                    return null;
                }

                var c = (char)this.buffer[this.position++];
                if (c == '\n')
                {
                    return line.ToString().TrimEnd('\r');
                }

                line.Append(c);
            }
        }

        public async Task<byte[]> ReadBytes(int count)
        {
            var bytes = new byte[count];
            var written = 0;
            while (written < count)
            {
                if (this.position == this.length && !await this.Fill())
                {
                    throw new EndOfStreamException();
                }

                var size = Math.Min(count - written, this.length - this.position);
                this.buffer.AsSpan(this.position, size).CopyTo(bytes.AsSpan(written));
                this.position += size;
                written += size;
            }

            return bytes;
        }

        public async Task Write(byte[] bytes)
            => await stream.WriteAsync(bytes, cancellationToken);

        private async Task<bool> Fill()
        {
            this.position = 0;
            this.length = await stream.ReadAsync(this.buffer, cancellationToken);
            return this.length > 0;
        }
    }
}
