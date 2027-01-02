using System.IO.Compression;
using System.Net;
using System.Text;
using ClusterPlugin;

// SE-3073: copies a 32 MB unit index a few times from a local HTTP server and checks the file, the revision, what the
// copies allocated and what stays on the heap, then a body that is cut off and one that stalls. The argument "old" copies
// the way the node did before (string, JSON document, bytes): the memory checks have to fail.
bool old = args.Contains("old");
int failed = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok)
        failed++;
}

var text = new StringBuilder("{\"Revision\":27096066,\"WallTicks\":1,\"AccountingSun\":[");
for (int frame = 0; text.Length < 32 << 20; frame += 7)
    text.Append(frame == 0 ? "" : ",")
        .Append("{\"Frame\":")
        .Append(frame)
        .Append(",\"Ticks\":166667}");
byte[] index = Encoding.UTF8.GetBytes(text.Append("],\"Units\":[],\"Characters\":[]}").ToString());
text = null;
var packed = new MemoryStream();
using (var zip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
    zip.Write(index);
byte[] zipped = packed.ToArray();
packed = null;

int port = Random.Shared.Next(40000, 60000);
string root = $"http://127.0.0.1:{port}/";
using var server = new HttpListener();
server.Prefixes.Add(root);
server.Start();
_ = Task.Run(async () =>
{
    while (true)
    {
        HttpListenerContext context = await server.GetContextAsync();
        _ = Task.Run(async () =>
        {
            Stream body = context.Response.OutputStream;
            switch (context.Request.Url!.AbsolutePath)
            {
                case "/zipped":
                case "/zipcut":
                    if (context.Request.Headers["Accept-Encoding"]?.Contains("gzip") != true)
                        break;
                    context.Response.AddHeader("Content-Encoding", "gzip");
                    await body.WriteAsync(
                        context.Request.Url.AbsolutePath == "/zipped"
                            ? zipped
                            : zipped.AsMemory(0, zipped.Length / 2)
                    );
                    break;
                case "/index":
                    // In pieces: the listener copies each write, and the checks count this process's allocations.
                    for (int at = 0; at < index.Length; at += 65536)
                        await body.WriteAsync(
                            index.AsMemory(at, Math.Min(65536, index.Length - at))
                        );
                    break;
                case "/cut":
                    await body.WriteAsync(index.AsMemory(0, index.Length / 2));
                    break;
                case "/stall":
                    await body.WriteAsync(index.AsMemory(0, 1000));
                    await body.FlushAsync();
                    await Task.Delay(Timeout.Infinite);
                    break;
            }
            context.Response.Close();
        });
    }
});

string file = Path.GetTempFileName();
try
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    long Kept()
    {
        for (int i = 0; i < 2; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        return GC.GetTotalMemory(false);
    }
    long keptBefore = Kept(),
        allocatedBefore = GC.GetTotalAllocatedBytes(true);
    (long Revision, long Bytes) copy = default;
    for (int i = 0; i < 5; i++)
        copy = old
            ? Buffered(client, root + "index", file)
            : UnitIndexDownload.ToFile(client, root + "index", file);
    long allocated = (GC.GetTotalAllocatedBytes(true) - allocatedBefore) >> 20,
        kept = (Kept() - keptBefore) >> 20;
    Check(copy == (27096066, index.Length), $"revision and size: {copy}");
    Check(File.ReadAllBytes(file).AsSpan().SequenceEqual(index), "the file is the index");
    Check(
        allocated < 32,
        $"5 copies of a {index.Length >> 20} MB index allocated {allocated} MB (limit 32)"
    );
    if (!old)
    {
        copy = UnitIndexDownload.ToFile(client, root + "zipped", file);
        Check(
            copy == (27096066, zipped.Length) && zipped.Length < index.Length / 3,
            $"gzipped, {copy.Bytes >> 10} of {index.Length >> 10} KB came over the link"
        );
        Check(
            File.ReadAllBytes(file).AsSpan().SequenceEqual(index),
            "the file of a gzipped index is plain"
        );
        Check(
            Throws<InvalidDataException>(() =>
                UnitIndexDownload.ToFile(client, root + "zipcut", file)
            ),
            "a cut-off gzipped index is refused"
        );
    }
    Check(kept < 8, $"{kept} MB more on the heap after a full collection (limit 8)");

    Check(
        Throws<InvalidDataException>(() => UnitIndexDownload.ToFile(client, root + "cut", file)),
        "a cut-off index is refused"
    );
    using var impatient = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
    Check(
        Throws<HttpRequestException>(() =>
            UnitIndexDownload.ToFile(impatient, root + "stall", file)
        ),
        "a body that stalls ends with the client's timeout"
    );
}
finally
{
    File.Delete(file);
}
Console.WriteLine(
    failed == 0 ? "unit-index-download: all passed" : $"unit-index-download: {failed} failed"
);
return failed == 0 ? 0 : 1;

static bool Throws<T>(Action action)
    where T : Exception
{
    try
    {
        action();
        return false;
    }
    catch (T)
    {
        return true;
    }
}

static (long, long) Buffered(HttpClient client, string url, string path)
{
    string json = client.GetStringAsync(url).GetAwaiter().GetResult();
    using var document = System.Text.Json.JsonDocument.Parse(json);
    byte[] bytes = Encoding.UTF8.GetBytes(json);
    File.WriteAllBytes(path, bytes);
    return (document.RootElement.GetProperty("Revision").GetInt64(), bytes.Length);
}
