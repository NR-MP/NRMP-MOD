using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;

namespace NightRunnersMP;

// runs off the game's thread, nothing in here may touch the game
internal static class Web
{
    private const int Tries = 3;
    private const int NextAddressMs = 300;
    private const double SlowSeconds = 5;

    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectCallback = Connect, ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    public static ManualLogSource Log;

    // again = safe to ask twice
    public static async Task<HttpResponseMessage> Send(string what, Func<HttpRequestMessage> make, bool again = true)
    {
        var tries = again ? Tries : 1;
        for (var i = 1; ; i++)
        {
            var started = DateTime.UtcNow;
            try
            {
                using var request = make();
                var answer = await Http.SendAsync(request);
                var took = (DateTime.UtcNow - started).TotalSeconds;
                if (answer.IsSuccessStatusCode)
                {
                    if (i > 1 || took > SlowSeconds)
                        Log?.LogInfo($"Website, {what}: answered on try {i} after {took:0.0} s");
                    return answer;
                }
                Log?.LogWarning($"Website, {what}: try {i} of {tries} got {Describe(answer)} after {took:0.0} s");
                if ((int)answer.StatusCode < 500 || i == tries)
                    return answer;
                answer.Dispose();
            }
            catch (Exception e)
            {
                Log?.LogWarning($"Website, {what}: try {i} of {tries} failed after {(DateTime.UtcNow - started).TotalSeconds:0.0} s, {Describe(e)}");
                if (i == tries)
                    throw;
            }
            await Task.Delay(i * 1000);
        }
    }

    private static string Describe(HttpResponseMessage answer)
    {
        var text = $"{(int)answer.StatusCode} {answer.ReasonPhrase}";
        // cloudflare's own block page, the worker never saw the call
        if (answer.Headers.TryGetValues("cf-mitigated", out var mitigated))
            text += $", cloudflare {string.Join(" ", mitigated)}";
        if (answer.Headers.TryGetValues("cf-ray", out var ray))
            text += $", ray {string.Join(" ", ray)}";
        return text;
    }

    private static string Describe(Exception e)
    {
        var cause = e.GetBaseException();
        return cause == e || cause.Message == e.Message ? e.Message : $"{e.Message} ({cause.Message})";
    }

    private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken cancel)
    {
        var started = DateTime.UtcNow;
        var step = "address lookup";
        try
        {
            var found = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancel);
            var lookup = (DateTime.UtcNow - started).TotalSeconds;
            started = DateTime.UtcNow;
            step = $"connecting to {found.Length} addresses";
            var stream = await Dial(found, context.DnsEndPoint.Port, cancel);
            Log?.LogInfo($"Website, connected: address lookup {lookup:0.0} s, connecting {(DateTime.UtcNow - started).TotalSeconds:0.0} s");
            return stream;
        }
        catch (Exception e)
        {
            Log?.LogWarning($"Website, {step} failed after {(DateTime.UtcNow - started).TotalSeconds:0.0} s, {Describe(e)}");
            throw;
        }
    }

    // a broken ipv6 route eats the whole wait before ipv4 gets its turn
    internal static async Task<Stream> Dial(IPAddress[] found, int port, CancellationToken cancel)
    {
        var addresses = new Queue<IPAddress>(found.OrderBy(a => a.AddressFamily == AddressFamily.InterNetworkV6));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var dials = new List<Task<Socket>>();
        Exception last = new SocketException((int)SocketError.HostNotFound);
        while (addresses.Count > 0 || dials.Count > 0)
        {
            if (addresses.Count > 0)
                dials.Add(Open(addresses.Dequeue(), port, stop.Token));
            Task any = Task.WhenAny(dials);
            await (addresses.Count > 0 ? Task.WhenAny(any, Task.Delay(NextAddressMs, stop.Token)) : any);
            foreach (var dial in dials.Where(d => d.IsCompleted).ToArray())
            {
                dials.Remove(dial);
                if (!dial.IsCompletedSuccessfully)
                {
                    last = dial.Exception?.GetBaseException() ?? new OperationCanceledException(cancel);
                    continue;
                }
                stop.Cancel();
                foreach (var late in dials)
                    _ = late.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; });
                return new NetworkStream(dial.Result, true);
            }
        }
        cancel.ThrowIfCancellationRequested();
        throw last;
    }

    private static async Task<Socket> Open(IPAddress address, int port, CancellationToken cancel)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancel);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
