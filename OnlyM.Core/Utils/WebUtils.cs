using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OnlyM.Core.Utils;

public static class WebUtils
{
    private const string UserAgent = "SoundBox (+https://soundboxsoftware.com)";

    // Small requests (page HTML, icons) give up after this; downloads of media files do not.
    private static readonly TimeSpan SmallRequestTimeout = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    // How long to wait on one address before also trying the next (RFC 8305 recommends 250ms).
    private static readonly TimeSpan ConnectionAttemptDelay = TimeSpan.FromMilliseconds(250);

    private static readonly Lazy<HttpClient> Client = new(CreateClient);

    /// <summary>
    /// Gets the shared client. It has no overall timeout (connecting times out after 15s),
    /// so callers should pass a cancellation token that limits how long a request can take.
    /// </summary>
    public static HttpClient SharedClient => Client.Value;

    public static string DownloadString(Uri address)
    {
        using var cts = new CancellationTokenSource(SmallRequestTimeout);
        using var response = Send(HttpMethod.Get, address, cts.Token);
        using var stream = response.Content.ReadAsStream(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static byte[] DownloadData(Uri address)
    {
        using var cts = new CancellationTokenSource(SmallRequestTimeout);
        using var response = Send(HttpMethod.Get, address, cts.Token);
        using var stream = response.Content.ReadAsStream(cts.Token);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public static void DownloadFile(Uri address, string localFile)
    {
        using var response = Send(HttpMethod.Get, address, CancellationToken.None);
        using var stream = response.Content.ReadAsStream();
        using var file = File.Create(localFile);
        stream.CopyTo(file);
    }

    public static bool UrlExists(Uri address)
    {
        try
        {
            using var cts = new CancellationTokenSource(SmallRequestTimeout);
            using var response = Send(HttpMethod.Head, address, cts.Token);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static HttpResponseMessage Send(HttpMethod method, Uri address, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, address);
        var response = Client.Value.Send(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            response.EnsureSuccessStatusCode();
        }
        catch
        {
            response.Dispose();
            throw;
        }

        return response;
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            ConnectCallback = ConnectAsync,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    /// <summary>
    /// Connects to the first address that answers, racing IPv6 and IPv4 ("Happy Eyeballs",
    /// RFC 8305). The default connect tries each address in turn, so where IPv6 is
    /// advertised but not routed it waits out the full TCP timeout (~21s) before trying IPv4.
    /// </summary>
    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var endPoint = context.DnsEndPoint;
        var addresses = InterleaveAddressFamilies(
            await Dns.GetHostAddressesAsync(endPoint.Host, cancellationToken).ConfigureAwait(false));

        if (addresses.Count == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        using var attemptsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var attempts = new List<Task<Socket>>();
        var nextAddress = 0;
        Exception? lastError = null;

        while (nextAddress < addresses.Count || attempts.Count > 0)
        {
            if (nextAddress < addresses.Count)
            {
                attempts.Add(ConnectToAddressAsync(addresses[nextAddress++], endPoint.Port, attemptsCts.Token));
            }

            if (nextAddress < addresses.Count)
            {
                // start the next attempt after a short delay, or sooner if one fails.
                await Task.WhenAny(Task.WhenAny(attempts), Task.Delay(ConnectionAttemptDelay, attemptsCts.Token))
                    .ConfigureAwait(false);
            }
            else
            {
                await Task.WhenAny(attempts).ConfigureAwait(false);
            }

            foreach (var attempt in attempts.Where(x => x.IsCompleted).ToList())
            {
                attempts.Remove(attempt);

                if (attempt.IsCompletedSuccessfully)
                {
                    attemptsCts.Cancel();
                    DisposeWhenConnected(attempts);
                    return new NetworkStream(attempt.Result, ownsSocket: true);
                }

                lastError = attempt.Exception?.InnerException ?? lastError;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw lastError ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async Task<Socket> ConnectToAddressAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static void DisposeWhenConnected(IEnumerable<Task<Socket>> losingAttempts)
    {
        // a losing attempt may still connect before it sees the cancellation.
        foreach (var attempt in losingAttempts)
        {
            _ = attempt.ContinueWith(
                t => t.Result.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
        }
    }

    private static List<IPAddress> InterleaveAddressFamilies(IPAddress[] addresses)
    {
        var ipv6 = new Queue<IPAddress>(addresses.Where(x => x.AddressFamily == AddressFamily.InterNetworkV6));
        var ipv4 = new Queue<IPAddress>(addresses.Where(x => x.AddressFamily == AddressFamily.InterNetwork));

        var result = new List<IPAddress>(ipv6.Count + ipv4.Count);
        while (ipv6.Count > 0 || ipv4.Count > 0)
        {
            if (ipv6.Count > 0)
            {
                result.Add(ipv6.Dequeue());
            }

            if (ipv4.Count > 0)
            {
                result.Add(ipv4.Dequeue());
            }
        }

        return result;
    }
}
