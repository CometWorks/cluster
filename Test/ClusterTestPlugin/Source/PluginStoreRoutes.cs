using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using PluginSdk.Storage;

namespace ClusterTestPlugin;

/// <summary>SE-2282: PluginSdk's shared store as a plugin on a node or the WA uses it, with timings.</summary>
internal static class PluginStoreRoutes
{
    private sealed class Step
    {
        public string name { get; set; }
        public string code { get; set; }
        public double ms { get; set; }

        // How long the calling thread was inside the calls before it got its tasks back
        public double heldMs { get; set; }
    }

    // Frame times since the last reset: what a plugin's storage work costs the game thread
    private static readonly Stopwatch FrameWatch = Stopwatch.StartNew();
    private static readonly List<double> Frames = new();
    private static double m_lastFrame;

    public static void Update()
    {
        double now = FrameWatch.Elapsed.TotalMilliseconds;
        lock (Frames)
        {
            if (m_lastFrame > 0 && Frames.Count < 200_000)
                Frames.Add(now - m_lastFrame);
            m_lastFrame = now;
        }
    }

    public static void Register()
    {
        // GET /test-frames[?reset=true] - the frames since the last reset: percentiles, threshold counts and the maximum
        // in ms. A game thread that waited for storage shows as one long frame.
        TestRoutes.Add(
            "GET",
            "/test-frames",
            context =>
            {
                double[] frames;
                lock (Frames)
                {
                    frames = Frames.OrderBy(ms => ms).ToArray();
                    if (context.Request.QueryString["reset"] == "true")
                        Frames.Clear();
                }
                double Percentile(double p) =>
                    frames.Length == 0 ? 0 : Math.Round(frames[(int)(frames.Length * p)], 1);
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        frames = frames.Length,
                        maxMs = frames.Length == 0 ? 0 : Math.Round(frames[^1], 1),
                        p50Ms = Percentile(0.5),
                        p95Ms = Percentile(0.95),
                        p99Ms = Percentile(0.99),
                        p999Ms = Percentile(0.999),
                        over16_7 = frames.Count(ms => ms > 16.7),
                        over33 = frames.Count(ms => ms > 33),
                        over50 = frames.Count(ms => ms > 50),
                        over100 = frames.Count(ms => ms > 100),
                    }
                );
            }
        );
        // GET /plugin-store?op=get&key=K
        // GET /plugin-store?op=put&key=K&text=T[&version=V|absent]     (no version: any)
        // GET /plugin-store?op=append&key=K&tag=T&count=N               N compare-and-set appends of a line "T-i"
        // GET /plugin-store?op=exercise&tag=T&size=BYTES[&thread=game]  the calls a Hangar-like plugin makes, timed;
        //                                                               thread=game starts each call on the game thread
        TestRoutes.Add(
            "GET",
            "/plugin-store",
            context =>
            {
                var query = context.Request.QueryString;
                SharedStore store = PluginStorage.GetSharedStore(PluginStorageRoutes.OwnId());
                string node = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
                switch (query["op"])
                {
                    case "get":
                    {
                        StoreResult read = store.GetAsync(query["key"]).GetAwaiter().GetResult();
                        TestRoutes.Json(
                            context,
                            200,
                            new
                            {
                                node,
                                code = read.Code.ToString(),
                                version = read.Version,
                                text = read.Data == null
                                    ? null
                                    : Encoding.UTF8.GetString(read.Data),
                            }
                        );
                        return;
                    }
                    case "put":
                    {
                        string version = query["version"];
                        StoreCondition condition =
                            version == null ? StoreCondition.Any
                            : version == "absent" ? StoreCondition.Absent
                            : StoreCondition.IfVersion(version);
                        StoreResult put = store
                            .PutAsync(
                                query["key"],
                                Encoding.UTF8.GetBytes(query["text"] ?? ""),
                                condition
                            )
                            .GetAwaiter()
                            .GetResult();
                        TestRoutes.Json(
                            context,
                            200,
                            new
                            {
                                node,
                                code = put.Code.ToString(),
                                version = put.Version,
                            }
                        );
                        return;
                    }
                    case "append":
                    {
                        int count = int.Parse(query["count"] ?? "10"),
                            conflicts = 0,
                            failed = 0;
                        for (int i = 0; i < count; i++)
                            while (true)
                            {
                                StoreResult read = store
                                    .GetAsync(query["key"])
                                    .GetAwaiter()
                                    .GetResult();
                                if (read.Code != StoreCode.Ok && read.Code != StoreCode.NotFound)
                                {
                                    failed++;
                                    break;
                                }
                                string lines =
                                    (read.Ok ? Encoding.UTF8.GetString(read.Data) : "")
                                    + query["tag"]
                                    + "-"
                                    + i
                                    + "\n";
                                StoreResult put = store
                                    .PutAsync(
                                        query["key"],
                                        Encoding.UTF8.GetBytes(lines),
                                        StoreCondition.IfVersion(read.Version)
                                    )
                                    .GetAwaiter()
                                    .GetResult();
                                if (put.Ok)
                                    break;
                                if (put.Code != StoreCode.Conflict)
                                {
                                    failed++;
                                    break;
                                }
                                conflicts++;
                            }
                        TestRoutes.Json(
                            context,
                            200,
                            new
                            {
                                node,
                                count,
                                conflicts,
                                failed,
                            }
                        );
                        return;
                    }
                    case "exercise":
                        TestRoutes.Json(
                            context,
                            200,
                            Exercise(
                                store,
                                node,
                                query["tag"] ?? "t",
                                int.Parse(query["size"] ?? "524288"),
                                query["thread"] == "game"
                            )
                        );
                        return;
                    default:
                        TestRoutes.Json(context, 400, new { error = "op" });
                        return;
                }
            }
        );
    }

    private static object Exercise(SharedStore store, string node, string tag, int size, bool game)
    {
        var steps = new List<Step>();
        // Runs the calls of one step: starts them on this thread or the game thread, then waits here.
        T Run<T>(string name, Func<Task<T>> call, Func<T, string> code)
        {
            var total = Stopwatch.StartNew();
            double held = 0;
            Task<T> Start()
            {
                var inside = Stopwatch.StartNew();
                Task<T> task = call();
                held = inside.Elapsed.TotalMilliseconds;
                return task;
            }
            T result = (game ? TestRoutes.OnGameThread(Start) : Start()).GetAwaiter().GetResult();
            steps.Add(
                new Step
                {
                    name = name,
                    code = code(result),
                    ms = Math.Round(total.Elapsed.TotalMilliseconds, 1),
                    heldMs = Math.Round(held, 2),
                }
            );
            return result;
        }
        string Code(StoreResult result) => result.Code.ToString();
        byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

        string record = "bed/" + tag + "/Players/1.xml",
            blobKey = "bed/" + tag + "/GridBlobs/1/a.sbc";
        var grid = new byte[size];
        new Random(size).NextBytes(grid);

        StoreResult created = Run(
            "put record (create)",
            () => store.PutAsync(record, Bytes(new string('x', 1400)), StoreCondition.Absent),
            Code
        );
        StoreResult read = Run("get record", () => store.GetAsync(record), Code);
        Run("get record, unchanged", () => store.GetAsync(record, read.Version), Code);
        StoreResult updated = Run(
            "compare-and-set record",
            () =>
                store.PutAsync(
                    record,
                    Bytes(new string('y', 1400)),
                    StoreCondition.IfVersion(read.Version)
                ),
            Code
        );
        Run(
            "compare-and-set, stale version",
            () => store.PutAsync(record, Bytes("z"), StoreCondition.IfVersion(read.Version)),
            Code
        );
        // The calls of a hangar save, load and remove, each as one step.
        StoreResult saved = Run(
            "hangar save",
            async () =>
            {
                StoreResult current = await store.GetAsync(record).ConfigureAwait(false);
                StoreUpload upload = await store
                    .StageAsync(blobKey, new MemoryStream(grid))
                    .ConfigureAwait(false);
                if (!upload.Ok)
                    return new StoreResult(upload.Code);
                return await store
                    .BatchAsync(
                        new[]
                        {
                            StoreOp.Commit(upload, StoreCondition.Absent),
                            StoreOp.Put(
                                record,
                                Bytes("<Entries>a</Entries>"),
                                StoreCondition.IfVersion(current.Version)
                            ),
                        }
                    )
                    .ConfigureAwait(false);
            },
            Code
        );
        bool equal = false;
        Run(
            "hangar load",
            async () =>
            {
                StoreResult current = await store.GetAsync(record).ConfigureAwait(false);
                StoreResult claim = await store
                    .PutAsync(
                        record,
                        Bytes("<Entries claimed='a'>a</Entries>"),
                        StoreCondition.IfVersion(current.Version)
                    )
                    .ConfigureAwait(false);
                if (!claim.Ok)
                    return claim;
                var sink = new MemoryStream(size);
                StoreResult blob = await store.DownloadAsync(blobKey, sink).ConfigureAwait(false);
                equal = blob.Ok && sink.ToArray().SequenceEqual(grid);
                return blob;
            },
            Code
        );
        Run(
            "hangar remove",
            async () =>
            {
                StoreResult current = await store.GetAsync(record).ConfigureAwait(false);
                return await store
                    .BatchAsync(
                        new[]
                        {
                            StoreOp.Put(
                                record,
                                Bytes("<Entries/>"),
                                StoreCondition.IfVersion(current.Version)
                            ),
                            StoreOp.Delete(blobKey, StoreCondition.Any),
                        }
                    )
                    .ConfigureAwait(false);
            },
            Code
        );
        StoreListing listing = Run(
            "list",
            () => store.ListAsync("bed/" + tag + "/"),
            result => result.Code.ToString()
        );
        Run("delete record", () => store.DeleteAsync(record, StoreCondition.Any), Code);
        return new
        {
            node,
            game,
            size,
            equal,
            listed = listing.Entries.Select(entry => entry.Key).ToArray(),
            steps,
        };
    }
}
