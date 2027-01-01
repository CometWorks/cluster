// SE-3307: one bad endpoint made the receiver refuse the whole report of a node. After 5 s without a report the node's
// programmable blocks left the cluster's directory, and unicast messages from other nodes no longer reached them.
using System;
using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;

int failures = 0;
void Check(bool condition, string what)
{
    Console.WriteLine((condition ? "ok   " : "FAIL ") + what);
    if (!condition)
        failures++;
}
var dropped = new List<string>();
ClusterIgcEndpoint[] Read(string payload)
{
    dropped.Clear();
    try
    {
        return IgcEndpointCodec.Read(payload, (_, check) => dropped.Add(check)).Endpoints;
    }
    catch (InvalidOperationException error)
    {
        Console.WriteLine("     refused: " + error.Message);
        return null;
    }
}

ClusterIgcEndpoint first = new("node-1", 101, 11, 7);
ClusterIgcEndpoint second = new("node-1", 102, 12, 7);
ClusterIgcEndpoint[] good = { first, second };
Check(
    Read(IgcEndpointCodec.Write(good))?.SequenceEqual(good) == true,
    "a good report is kept as it is"
);
Check(dropped.Count == 0, "nothing is dropped from it");
Check(Read(IgcEndpointCodec.Write([]))?.Length == 0, "an empty report is accepted");

var bad = new Dictionary<string, ClusterIgcEndpoint>
{
    ["no-origin"] = new("", 103, 13, 7),
    ["long-origin"] = new(new string('n', 129), 103, 13, 7),
    ["no-block-id"] = new("node-1", 0, 13, 7),
    ["no-grid-id"] = new("node-1", 103, 0, 7),
    ["duplicate-block"] = first with { GridEntityId = 13 },
};
foreach ((string reason, ClusterIgcEndpoint endpoint) in bad)
{
    Check(
        Read(IgcEndpointCodec.Write(good.Append(endpoint)))?.SequenceEqual(good) == true,
        reason + ": only that endpoint is dropped"
    );
    Check(dropped.SequenceEqual([reason]), reason + ": the failed check is named");
}
Check(
    Read(IgcEndpointCodec.Write(good).Replace("[{", "[null,{"))?.SequenceEqual(good) == true,
    "null: only that endpoint is dropped"
);
Check(dropped.SequenceEqual(["null"]), "null: the failed check is named");

Check(Read(null) == null, "no payload is refused");
Check(Read("null") == null, "a payload without a snapshot is refused");
Check(Read("{}") == null, "a snapshot without endpoints is refused");
Check(
    Read(
        IgcEndpointCodec.Write(
            Enumerable
                .Range(1, IgcEndpointCodec.MaxEndpoints + 1)
                .Select(i => new ClusterIgcEndpoint("n", i, 1, 1))
        )
    ) == null,
    "more endpoints than the limit are refused"
);

Console.WriteLine(failures == 0 ? "PASS" : $"FAIL: {failures}");
return failures == 0 ? 0 : 1;
