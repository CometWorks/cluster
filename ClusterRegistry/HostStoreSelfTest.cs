using System.Text.Json;

namespace ClusterRegistry;

/// <summary>T-0340 step 1 (HostStore.cs): the catalogue re-keyed from node holders to host holders at load, and the
/// re-keyed database loaded by the package before this ticket (the same code with the switch off).</summary>
internal static partial class SelfTest
{
    /// <summary><see cref="BootServing"/> for a node on another host than the gateway's: with the gateway host known, such
    /// a node must advertise an address the gateway can reach (nothing listens on it here).</summary>
    private static NodeRegistration BootServingRemote(
        NodeControlFixture f,
        string node,
        string host,
        bool spare = false
    )
    {
        int n = NodeControlFixture.Number(node);
        NodeRegistration row = f.Registry.RegisterNode(
            Join(node, $"10.0.0.2:{27100 + n}", Guid.NewGuid()) with
            {
                Host = host,
                Pid = 40000 + n,
                ControlEndpoint = $"http://10.0.0.2:{29500 + n}",
                HostStore = true,
            }
        );
        f.Registry.Heartbeat(row.Node, row.Epoch, serving: !spare);
        return f.Row(node);
    }

    /// <summary>The planned nodes of a host, by id.</summary>
    private static string[] PlannedOn(NodeControlFixture f, string host) =>
        [
            .. f.View()
                .Nodes.Where(x => x.Host == host)
                .Select(x => x.Node)
                .OrderBy(NodeControlFixture.Number),
        ];

    /// <summary>A fixture whose registry loaded with the host store in force (the store directory exists, the switch is on).
    /// The caller switches <see cref="GatewayRegistry.HostStoreEnabled"/> off again and deletes <paramref name="top"/>.</summary>
    private static NodeControlFixture HostStoreFixture(
        string name,
        out string top,
        params (string Host, int Serving, int Spares)[] hosts
    )
    {
        top = Directory.CreateTempSubdirectory(name + "-").FullName;
        var f = new NodeControlFixture(name, Path.Combine(top, "run", "gateway-registry"))
        {
            GatewayHost = "polaris",
        };
        f.Apply(hosts);
        Directory.CreateDirectory(Path.Combine(f.Registry.RunRoot, "saves", "polaris"));
        GatewayRegistry.HostStoreEnabled = true;
        f.Reopen();
        foreach ((string host, _, _) in hosts)
        {
            string[] planned = PlannedOn(f, host);
            int serving = hosts.Single(x => x.Host == host).Serving;
            for (int i = 0; i < planned.Length; i++)
                if (host == "polaris")
                    f.Registry.Heartbeat(
                        BootServing(f, planned[i]).Node,
                        f.Row(planned[i]).Epoch,
                        serving: i < serving
                    );
                else
                    BootServingRemote(f, planned[i], host, spare: i >= serving);
        }
        return f;
    }

    /// <summary>The node's process dies: it stops heartbeating and its lease expires (outside a network window: Dead).</summary>
    private static void Kill(NodeControlFixture f, string node)
    {
        f.Silent.Add(node);
        f.Advance(15);
    }

    // T-0340 step 4, the shared file rules (ClusterProtocol.HostSaveStore, the code both plugins run): the node's path is
    // the registry's; an install never replaces a file that is already the right one, under contention exactly one
    // writer puts it there; a second save with other content under the same id is refused; a fetched copy replaces a
    // damaged file. No temporary file is left behind.
    private static void TestHostStoreInstall()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("host-store-install: " + what);
        }
        var id = new SaveId(0x2A, 3, 7);
        Check(
            ClusterProtocol.HostSaveStore.PartitionSave(
                ClusterProtocol.HostSaveStore.NodeSaves(
                    "/run/node-7-data",
                    "polaris",
                    store: false
                ),
                id.Partition,
                id.Generation,
                id.Sequence
            ) == SavePathOf("node-7", id),
            "not told to use the store: a node's save path is the one in its data dir"
        );
        string saves = ClusterProtocol.HostSaveStore.NodeSaves(
            "/run/node-7-data/",
            "polaris",
            store: true
        );
        Check(
            ClusterProtocol.HostSaveStore.PartitionSave(
                saves,
                id.Partition,
                id.Generation,
                id.Sequence
            ) == GatewayRegistry.HostStorePath("/run", "polaris", id)
                && ClusterProtocol.HostSaveStore.GlobalSave(saves, 2, 11)
                    == GatewayRegistry.HostStorePath("/run", "polaris", new GlobalSaveId(2, 11)),
            "told to use the store: a node computes the store paths the registry computes"
        );
        // A store-mode node asked for a save that was never moved reads it where it still is.
        string mixed = Directory.CreateTempSubdirectory("host-held-").FullName;
        try
        {
            string store = Path.Combine(mixed, "store.mps"),
                legacy = Path.Combine(mixed, "legacy.mps");
            Check(
                ClusterProtocol.HostSaveStore.Held(store, legacy) == store,
                "neither file: the store path (the read fails there, as it did)"
            );
            File.WriteAllText(legacy, "old");
            Check(
                ClusterProtocol.HostSaveStore.Held(store, legacy) == legacy,
                "only the node-dir file exists: the node reads the legacy location"
            );
            File.WriteAllText(store, "new");
            Check(
                ClusterProtocol.HostSaveStore.Held(store, legacy) == store,
                "the store file wins once it is there"
            );
        }
        finally
        {
            Directory.Delete(mixed, true);
        }

        string top = Directory.CreateTempSubdirectory("host-install-").FullName;
        try
        {
            const int Writers = 8;
            string Final(string name) => Path.Combine(top, "P-1", name);
            Directory.CreateDirectory(Path.Combine(top, "P-1"));
            byte[] Bytes(int seed) =>
                [.. Enumerable.Range(0, 20_000).Select(i => (byte)(i * 31 + seed))];
            bool? Judge(string path, byte[] wanted) =>
                File.ReadAllBytes(path) is var found && found.AsSpan().SequenceEqual(wanted) ? true
                : found.Length == wanted.Length ? false
                : null;
            // Each writer: its own temporary file, then the install; all released together.
            (int Installed, int Already, int Refused) Race(
                string final,
                Func<int, byte[]> content,
                bool replaceOther
            )
            {
                int installed = 0,
                    already = 0,
                    refused = 0;
                using var start = new ManualResetEventSlim();
                Thread[] threads =
                [
                    .. Enumerable
                        .Range(0, Writers)
                        .Select(writer => new Thread(() =>
                        {
                            byte[] bytes = content(writer);
                            string temporary = ClusterProtocol.HostSaveStore.Temporary(
                                final,
                                "node-" + writer
                            );
                            File.WriteAllBytes(temporary, bytes);
                            start.Wait();
                            try
                            {
                                if (
                                    ClusterProtocol.HostSaveStore.Install(
                                        temporary,
                                        final,
                                        path => Judge(path, bytes),
                                        replaceOther
                                    )
                                )
                                    Interlocked.Increment(ref installed);
                                else
                                    Interlocked.Increment(ref already);
                            }
                            catch (IOException)
                            {
                                Interlocked.Increment(ref refused);
                            }
                        })),
                ];
                foreach (Thread thread in threads)
                    thread.Start();
                start.Set();
                foreach (Thread thread in threads)
                    thread.Join();
                return (installed, already, refused);
            }

            for (int round = 0; round < 25; round++)
            {
                // Two downloaders (and six more) of one save: the same bytes.
                string same = Final($"same-{round}.mps");
                (int installed, int already, int refused) = Race(
                    same,
                    _ => Bytes(1),
                    replaceOther: true
                );
                Check(
                    installed == 1
                        && already == Writers - 1
                        && refused == 0
                        && File.ReadAllBytes(same).AsSpan().SequenceEqual(Bytes(1)),
                    $"the same file from {Writers} nodes: one installs it, the others find it there ({installed}/{already}/{refused})"
                );
                // Two writers of one save id with different content: the first stays, the others are refused.
                string differ = Final($"differ-{round}.mps");
                (installed, already, refused) = Race(
                    differ,
                    writer => Bytes(writer),
                    replaceOther: false
                );
                byte[] kept = File.ReadAllBytes(differ);
                Check(
                    installed == 1
                        && already == 0
                        && refused == Writers - 1
                        && Enumerable
                            .Range(0, Writers)
                            .Any(writer => kept.AsSpan().SequenceEqual(Bytes(writer))),
                    $"different content under one id: one writer wins whole, the others are refused ({installed}/{already}/{refused})"
                );
            }
            // A fetched copy, verified against the catalogue, replaces a torn file and a wrong one; a writer does not replace a wrong one.
            string torn = Final("torn.mps");
            File.WriteAllBytes(torn, [1, 2, 3]);
            string fetched = ClusterProtocol.HostSaveStore.Temporary(torn, "node-1");
            File.WriteAllBytes(fetched, Bytes(5));
            Check(
                ClusterProtocol.HostSaveStore.Install(
                    fetched,
                    torn,
                    path => Judge(path, Bytes(5)),
                    replaceOther: false
                ) && File.ReadAllBytes(torn).AsSpan().SequenceEqual(Bytes(5)),
                "a damaged file is replaced, by a writer too"
            );
            fetched = ClusterProtocol.HostSaveStore.Partial(torn, "node-2");
            File.WriteAllBytes(fetched, Bytes(6));
            Check(
                ClusterProtocol.HostSaveStore.Install(
                    fetched,
                    torn,
                    path => Judge(path, Bytes(6)),
                    replaceOther: true
                ) && File.ReadAllBytes(torn).AsSpan().SequenceEqual(Bytes(6)),
                "a fetched copy replaces a readable file with other content"
            );
            Check(
                ClusterProtocol.HostSaveStore.Partial(torn, "node-1")
                    != ClusterProtocol.HostSaveStore.Partial(torn, "node-2")
                    && Path.GetFileName(ClusterProtocol.HostSaveStore.Temporary(torn, "node-9"))
                        .Contains(".node-9."),
                "partial and temporary names carry the node id"
            );
            string[] left =
            [
                .. Directory
                    .EnumerateFiles(Path.Combine(top, "P-1"))
                    .Where(path => !path.EndsWith(".mps", StringComparison.Ordinal)),
            ];
            Check(
                left.Length == 0,
                "no temporary file is left: " + string.Join(",", left.Select(Path.GetFileName))
            );
        }
        finally
        {
            Directory.Delete(top, true);
        }
        Console.WriteLine(
            "host-store-install: node and registry compute one store path; 25 rounds of 8 concurrent installs - one installs, the rest find it (same bytes) or are refused (other bytes); damaged files replaced; no temporaries left"
        );
    }

    // T-0340 step 4. Global saves in the host store: the World Authority (it runs on the gateway host, outside node
    // control) registers its host as the holder when it wrote the store path; a node of a host without a copy is handed
    // the save with a live server of a holding host as its source; the recovery answer names such a server too.
    private static void TestHostStoreGlobals()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("host-store-globals: " + what);
        }
        NodeControlFixture f = HostStoreFixture(
            "host-globals",
            out string top,
            ("polaris", 2, 0),
            ("ai", 1, 0)
        );
        try
        {
            string[] polaris = PlannedOn(f, "polaris");
            string ai = PlannedOn(f, "ai").Single();
            NodeRegistration wa = f.Registry.RegisterNode(
                Join("wa-1", "127.0.0.1:28500", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    Host = "polaris",
                    Pid = 77,
                    ControlEndpoint = "http://127.0.0.1:29419",
                }
            );
            string Store(string host, GlobalSaveId id) =>
                GatewayRegistry.HostStorePath(f.Registry.RunRoot, host, id);
            var id = new GlobalSaveId(wa.AuthorityGeneration, 1);
            f.Registry.RegisterGlobalSave(
                id,
                wa.Node,
                wa.Epoch,
                SaveKind.Periodic,
                42,
                "global",
                123,
                Store("polaris", id),
                wa.ControlEndpoint!
            );
            GlobalSaveRegistration Global(GlobalSaveId which) =>
                f.Registry.GlobalSaves().Single(x => x.SaveId == which);
            Check(
                Global(id).LocationHolders.Single() is { Value: "host:polaris" } held
                    && held.Key == Store("polaris", id)
                    && Global(id).HolderEndpoints.Count == 0,
                "the World Authority's global save in the store is held by the gateway host"
            );
            Check(
                f.Registry.ReplicaWork(polaris[0], f.Row(polaris[0]).Epoch).All(x => !x.Global),
                "a node of the holding host is not handed it"
            );
            ReplicaDirective work = f.Registry.ReplicaWork(ai, f.Row(ai).Epoch).Single();
            Check(
                work.Global
                    && work.SaveId.Generation == id.Generation
                    && work.SaveId.Sequence == id.Sequence
                    && work.Sources.Single() is { Holder: "host:polaris" } source
                    && polaris.Any(node => f.Row(node).ControlEndpoint == source.Endpoint),
                "the ai node is handed it, from a live polaris node"
            );
            GlobalSaveRegistration offered = f.Registry.NewestGlobalSaveForRecovery()!;
            Check(
                offered.SaveId == id
                    && offered.HolderEndpoints.Single() is { Key: "host:polaris" } server
                    && polaris.Any(node => f.Row(node).ControlEndpoint == server.Value),
                "the recovery answer names a live server of the holding host"
            );
            NodeRegistration remote = f.Row(ai);
            f.Registry.RegisterGlobalHolder(
                id,
                ai,
                remote.Epoch,
                42,
                "global",
                Store("ai", id),
                remote.ControlEndpoint!
            );
            Check(
                Global(id).LocationHolders.Values.Order().SequenceEqual(["host:ai", "host:polaris"])
                    && Global(id).HolderEndpoints.Count == 0
                    && f.Live()
                        .All(node => f.Registry.ReplicaWork(node, f.Row(node).Epoch).Length == 0),
                "with a copy on both planned hosts nobody is handed it"
            );
            // T-0399: the ai store's copy tore and the ai node's scrub withdraws it (node + its store path, as it registered).
            // A polaris node naming the ai store path is not that holder: no-op. The ai host is then handed a fresh copy.
            Check(
                !f.Registry.WithdrawGlobalHolder(
                    id,
                    polaris[0],
                    f.Row(polaris[0]).Epoch,
                    Store("ai", id)
                )
                    && Global(id).LocationHolders.Count == 2,
                "another host's node cannot withdraw a host's copy"
            );
            Check(
                f.Registry.WithdrawGlobalHolder(id, ai, remote.Epoch, Store("ai", id))
                    && Global(id).LocationHolders.Values.SequenceEqual(["host:polaris"]),
                "the host's own node withdraws the host's copy"
            );
            Check(
                f.Registry.ReplicaWork(ai, f.Row(ai).Epoch).Single() is { Global: true } rework
                    && rework.Sources.Single().Holder == "host:polaris",
                "a withdrawn host copy is replicated again, from the other host"
            );
            f.Registry.RegisterGlobalHolder(
                id,
                ai,
                remote.Epoch,
                42,
                "global",
                Store("ai", id),
                remote.ControlEndpoint!
            );
            // A location that is not the store path stays node-held, as before.
            var next = new GlobalSaveId(wa.AuthorityGeneration, 2);
            f.Registry.RegisterGlobalSave(
                next,
                wa.Node,
                wa.Epoch,
                SaveKind.Periodic,
                43,
                "global2",
                124,
                "/run/wa-1-data/cluster/saves/GLOBAL/other.mps",
                wa.ControlEndpoint!
            );
            Check(
                Global(next).LocationHolders.Single().Value == "wa-1"
                    && Global(next).HolderEndpoints.ContainsKey("wa-1"),
                "a global save outside the store is held by its node"
            );
        }
        finally
        {
            GatewayRegistry.HostStoreEnabled = false;
            f.Dispose();
            Directory.Delete(top, true);
        }
        Console.WriteLine(
            "host-store-globals: a global save in the store is host-held (the World Authority's host is the gateway's), replicated to the host without a copy from a live server, offered to recovery with one"
        );
    }

    // T-0340: the registry is the single authority for store mode. A node offers (it could use the store); the
    // registration answer says whether it does. Both directions: a registry not in store mode answers no to a node
    // that offers; a registry in store mode answers no - and logs a WARNING - to a node that cannot (it does not
    // offer, or it does not report the host the plan runs it on). The status field shows the mode, each store and the
    // live nodes left legacy.
    private static void TestHostStoreMode()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("host-store-mode: " + what);
        }
        static JsonElement Status(NodeControlFixture f) =>
            JsonSerializer.SerializeToElement(f.Registry.Status()).GetProperty("hostStore");
        string top = Directory.CreateTempSubdirectory("host-mode-").FullName;
        var f = new NodeControlFixture("host-mode", Path.Combine(top, "run", "gateway-registry"))
        {
            GatewayHost = "polaris",
        };
        TextWriter console = Console.Out;
        try
        {
            f.Apply([("polaris", 3, 0), ("ai", 2, 0)]);
            string[] polaris = PlannedOn(f, "polaris"),
                ai = PlannedOn(f, "ai");
            // The registry is not in store mode: a node that offers is told no, and nothing is logged about it.
            var log = new StringWriter();
            Console.SetOut(log);
            Check(
                !BootServing(f, polaris[0]).HostStore,
                "a registry that is not in store mode tells an offering node no"
            );
            Console.SetOut(console);
            Check(!log.ToString().Contains("host store"), "and logs nothing about the host store");
            JsonElement status = Status(f);
            Check(
                !status.GetProperty("enabled").GetBoolean()
                    && status.GetProperty("hosts").EnumerateObject().Count() == 0
                    && status.GetProperty("legacyNodes").GetArrayLength() == 0,
                "status: not in store mode"
            );

            Directory.CreateDirectory(Path.Combine(f.Registry.RunRoot, "saves", "polaris"));
            GatewayRegistry.HostStoreEnabled = true;
            f.Reopen();
            f.Heartbeat(polaris[0]);
            log = new StringWriter();
            Console.SetOut(log);
            NodeRegistration told = BootServing(f, polaris[1]);
            Check(
                told.HostStore && JsonSerializer.Serialize(told).Contains("\"HostStore\":true"),
                "store mode: a node that offers and reports its plan host is told yes, in the registration answer"
            );
            Check(BootServingRemote(f, ai[0], "ai").HostStore, "on every host of the plan");
            Check(
                !log.ToString().Contains("WARNING"),
                "a node that is told yes is not warned about"
            );
            // A node that cannot: the plugin before this ticket never offers.
            NodeRegistration old = f.Registry.RegisterNode(
                Join(
                    polaris[2],
                    $"127.0.0.1:{27100 + NodeControlFixture.Number(polaris[2])}",
                    Guid.NewGuid()
                ) with
                {
                    Host = "polaris",
                    Pid = 41000,
                    ControlEndpoint = "http://127.0.0.1:29990",
                }
            );
            f.Registry.Heartbeat(old.Node, old.Epoch, serving: true);
            Check(
                !old.HostStore
                    && log.ToString()
                        .Contains(
                            $"WARNING: host store: {polaris[2]} keeps its saves in its own data dir"
                        ),
                "store mode: a node that does not offer is told no and the registry logs a WARNING naming it"
            );
            // A node that does not know its host: no host name, so the store directory cannot be agreed on.
            log.GetStringBuilder().Clear();
            NodeRegistration hostless = f.Registry.RegisterNode(
                Join(
                    ai[1],
                    $"10.0.0.2:{27100 + NodeControlFixture.Number(ai[1])}",
                    Guid.NewGuid()
                ) with
                {
                    Pid = 41001,
                    ControlEndpoint = "http://10.0.0.2:29991",
                    HostStore = true,
                }
            );
            f.Registry.Heartbeat(hostless.Node, hostless.Epoch, serving: true);
            Check(
                !hostless.HostStore
                    && log.ToString()
                        .Contains(
                            $"WARNING: host store: {ai[1]} keeps its saves in its own data dir"
                        ),
                "store mode: a node that reports no host is told no, with a WARNING"
            );
            Console.SetOut(console);

            status = Status(f);
            string[] legacy =
            [
                .. status.GetProperty("legacyNodes").EnumerateArray().Select(x => x.GetString()!),
            ];
            Check(
                status.GetProperty("enabled").GetBoolean()
                    && legacy
                        .Order()
                        .SequenceEqual(new[] { polaris[0], polaris[2], ai[1] }.Order()),
                "status: store mode, and the live nodes that keep node-held saves (one registered before the mode, two refused): "
                    + string.Join(",", legacy)
            );
            JsonElement Host(string name) => Status(f).GetProperty("hosts").GetProperty(name);
            Check(
                Host("polaris").GetProperty("state").GetString() == "Serving"
                    && Host("ai").GetProperty("state").GetString() == "Serving"
                    && Host("polaris").GetProperty("saves").GetInt32() == 0,
                "status: each planned host's store state"
            );
        }
        finally
        {
            Console.SetOut(console);
            GatewayRegistry.HostStoreEnabled = false;
            f.Dispose();
            Directory.Delete(top, true);
        }
        Console.WriteLine(
            "host-store-mode: the registration answer carries store mode (yes only from a store-mode registry to a node that offers and "
                + "reports its plan host; a refusal is a WARNING); status hostStore = enabled, per-host state, legacy nodes"
        );
    }
}
