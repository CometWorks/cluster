using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ClusterRegistry;

/// <summary>SE-3241: how the state of a player's view gets from one node to the next. For a player among large grids it is
/// hundreds of kilobytes, and between regions a connection that loses packets carries some 60 kB/s: 10 s, the
/// limit of any other node call, was too short, and the player was reconnected.</summary>
internal sealed partial class DirectGateway
{
    /// <summary>The state as the source gave it: <paramref name="Bytes"/> when the target takes it as it is, else
    /// the Base64 of every node before SE-3241. SE-3074: neither while the target has it already, from
    /// <paramref name="Source"/> and under the name <paramref name="Change"/>.</summary>
    internal sealed record PlayerView(
        string? Text,
        byte[]? Bytes = null,
        NodeRegistration? Source = null,
        string? Change = null
    );

    /// <summary>SE-3074: both nodes are in one region and the Gateway is in another one: the view stays there. The source
    /// sends it to the target, or answers with it when that fails.</summary>
    private bool KeepsViewInRegion(string source, string target) =>
        RegionOfNode(source) is { } region
        && region == RegionOfNode(target)
        && region != _options.Region;

    /// <summary>The view itself: from the source's copy when it went straight to the target.</summary>
    private async Task<PlayerView> InHand(PlayerView view, ulong client) =>
        view.Source == null
            ? view
            : new PlayerView(
                null,
                (
                    await FetchView(
                        view.Source,
                        $"character-view?client={client}&change={view.Change}"
                    )
                ).View
            );

    /// <summary>How long a node may take to answer, as in any other call. While a view is under way: to go on sending it, or
    /// to answer something else.</summary>
    internal static TimeSpan ViewAnswerTimeout = TimeSpan.FromSeconds(10);

    private const string ViewType = "application/octet-stream";

    /// <summary>What a view may take in all, once its source answers. The player stands still meanwhile, which is the
    /// smaller harm than a reconnect.</summary>
    internal static readonly TimeSpan ViewLimit = TimeSpan.FromSeconds(30);

    /// <summary>The source's answer to character-release: JSON, and behind its line end the view.</summary>
    private async Task<(JsonElement Answer, byte[]? View)> FetchView(
        NodeRegistration node,
        string route
    )
    {
        var watch = Stopwatch.StartNew();
        using var ended = new CancellationTokenSource(ViewAnswerTimeout);
        string what = $"{node.Node} /cluster/{route.Split('?')[0]}";
        long length = -1;
        int got = 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, NodeUrl(node, route));
            using HttpResponseMessage response = await _viewHttp.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ended.Token
            );
            if (response.Content.Headers.ContentType?.MediaType != ViewType)
                return (await AnswerOf(node, route, response, ended.Token), null);
            length = response.Content.Headers.ContentLength ?? 0;
            if (length > Array.MaxLength)
                throw new InvalidOperationException($"{what} answered {length} bytes");
            ended.CancelAfter(ViewLimit - watch.Elapsed);
            var answer = new byte[length];
            Stream body = await response.Content.ReadAsStreamAsync(ended.Token);
            while (got < length)
            {
                int count = await body.ReadAsync(answer.AsMemory(got), ended.Token)
                    .AsTask()
                    .WaitAsync(ViewAnswerTimeout, ended.Token);
                got +=
                    count != 0
                        ? count
                        : throw new IOException($"{what} ended after {got} of {length} bytes");
            }
            int line = Array.IndexOf(answer, (byte)'\n');
            using JsonDocument json = JsonDocument.Parse(answer.AsMemory(0, line));
            return (json.RootElement.Clone(), answer[(line + 1)..]);
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException)
        {
            throw new TimeoutException(
                length < 0
                    ? $"{what} didn't answer in {watch.ElapsedMilliseconds} ms"
                    : $"{what}: only {got} of {length} bytes came in {watch.ElapsedMilliseconds} ms"
            );
        }
    }

    /// <summary>Has <paramref name="node"/> adopt the client's view. A node that is gone is noticed as soon as in any other
    /// call: while the view is under way it has to answer <paramref name="alive"/>, or its heartbeats come. The answer can be
    /// held up on a busy link, or behind another request.</summary>
    private async Task SendView(NodeRegistration node, string route, byte[] view, string alive)
    {
        var watch = Stopwatch.StartNew();
        using var ended = new CancellationTokenSource(ViewLimit);
        bool Heard() =>
            _registry!
                .Nodes()
                .Any(x =>
                    x.Node == node.Node
                    && x.Epoch == node.Epoch
                    && DateTimeOffset.UtcNow - x.Heard < ViewAnswerTimeout / 2
                );
        async Task Answers()
        {
            TimeSpan pause = ViewAnswerTimeout / 5;
            while (true)
            {
                await Task.Delay(pause, ended.Token);
                try
                {
                    await PostNode(node, alive, "")
                        .WaitAsync(ViewAnswerTimeout - pause, ended.Token);
                }
                catch (Exception) when (!ended.IsCancellationRequested && Heard()) { }
            }
        }
        async Task Post()
        {
            using var body = new ByteArrayContent(view);
            body.Headers.ContentType = new MediaTypeHeaderValue(ViewType);
            using HttpResponseMessage response = await _viewHttp.PostAsync(
                NodeUrl(node, route),
                body,
                ended.Token
            );
            await AnswerOf(node, route, response, ended.Token);
        }
        try
        {
            await await Task.WhenAny(Post(), Answers());
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException)
        {
            throw new TimeoutException(
                $"{node.Node} /cluster/{route.Split('?')[0]}: a view of {view.Length} bytes wasn't taken in {watch.ElapsedMilliseconds} ms",
                e
            );
        }
        finally
        {
            ended.Cancel();
        }
    }
}

internal static partial class SelfTest
{
    /// <summary>SE-3241: a view that is slow to come or to go is waited for, a node that stopped isn't.</summary>
    private static void TestViewTransfer()
    {
        TimeSpan usual = DirectGateway.ViewAnswerTimeout;
        using var bed = new UnitsOnlyGatewayBed();
        int port = FreeTcpPort();
        using var node = new HttpListener();
        node.Prefixes.Add($"http://127.0.0.1:{port}/");
        node.Start();
        bool stops = false,
            answers = true;
        byte[] view = new byte[100_000];
        new Random(1).NextBytes(view);
        byte[]? taken = null;
        async Task Serve(HttpListenerContext context)
        {
            switch (context.Request.Url!.AbsolutePath.Split('/')[^1])
            {
                case "character-release":
                    byte[] all = [.. "{\"death\":null}\n"u8, .. view];
                    context.Response.ContentType = "application/octet-stream";
                    context.Response.ContentLength64 = all.Length;
                    foreach (byte[] part in all.Chunk(all.Length / 6 + 1))
                    {
                        await context.Response.OutputStream.WriteAsync(part);
                        await Task.Delay(stops ? 60_000 : 250);
                    }
                    break;
                case "character-view" when context.Request.QueryString["change"] == "gone":
                    context.Response.StatusCode = 410;
                    break;
                case "character-view":
                    byte[] copy = [.. "{}\n"u8, .. view];
                    context.Response.ContentType = "application/octet-stream";
                    context.Response.ContentLength64 = copy.Length;
                    await context.Response.OutputStream.WriteAsync(copy);
                    break;
                case "adopt-ready":
                    var body = new MemoryStream();
                    await context.Request.InputStream.CopyToAsync(body);
                    await Task.Delay(1500);
                    taken = body.ToArray();
                    break;
                case "character-bind" when !answers:
                    return;
            }
            context.Response.Close();
        }
        _ = Task.Run(async () =>
        {
            while (true)
                _ = Serve(await node.GetContextAsync());
        });
        NodeRegistration row = bed.Registry.RegisterNode(
            Join("two", "127.0.0.1:28481", Guid.NewGuid()) with
            {
                ControlEndpoint = $"http://127.0.0.1:{port}",
            }
        );
        void Ends(Task call, bool well, string what)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                call.GetAwaiter().GetResult();
                Assert(well);
            }
            catch (TimeoutException) when (!well)
            {
                Assert(watch.ElapsedMilliseconds < 1400);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException("view-transfer: " + what, e);
            }
        }
        Task<(JsonElement, byte[]?)> Fetch() =>
            (Task<(JsonElement, byte[]?)>)
                bed.Call("FetchView", row, "character-release?client=1&small=true")!;
        // SE-3074: the target lost a view that went to it straight from the source, or the client goes elsewhere.
        DirectGateway.PlayerView InHand(string change) =>
            (
                (Task<DirectGateway.PlayerView>)
                    bed.Call("InHand", new DirectGateway.PlayerView(null, null, row, change), 1UL)!
            )
                .GetAwaiter()
                .GetResult();
        Assert(InHand("a").Bytes!.SequenceEqual(view));
        try
        {
            InHand("gone");
            Assert(false);
        }
        catch (InvalidOperationException e)
            when (e.Message.Contains("answered 410", StringComparison.Ordinal)) { }
        Task Send() =>
            (Task)
                bed.Call("SendView", row, "adopt-ready?client=1", view, "character-bind?client=1")!;
        DirectGateway.ViewAnswerTimeout = TimeSpan.FromSeconds(1);
        try
        {
            Task<(JsonElement, byte[]?)> fetched = Fetch();
            Ends(fetched, true, "a view that comes slowly is waited for");
            Assert(fetched.Result.Item2!.SequenceEqual(view));
            Ends(Send(), true, "a view that is taken slowly is waited for");
            Assert(taken!.SequenceEqual(view));
            stops = true;
            Ends(Fetch(), false, "a source that stops is noticed");
            answers = false;
            using (
                new Timer(
                    _ => bed.Registry.Heartbeat(row.Node, row.Epoch, serving: true),
                    null,
                    0,
                    100
                )
            )
                Ends(Send(), true, "a target that is only busy is waited for");
            Thread.Sleep(600);
            Ends(Send(), false, "a target that stops is noticed");
        }
        finally
        {
            DirectGateway.ViewAnswerTimeout = usual;
        }
    }
}
