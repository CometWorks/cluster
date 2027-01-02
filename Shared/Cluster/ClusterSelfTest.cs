using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using VRage.Game;
using VRage.Library.Utils;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.Replication;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// In-process checks for the parts of the node that are pure functions of their input: the
/// membership algorithm and the partition save container. TestPlan.md calls these Tier 1/2 and class
/// E - "membership is plain data" - so they belong here rather than in a scenario that boots a
/// cluster and infers the algorithm from where entities ended up.
///
/// Addressable by section (<c>GET /cluster/self-test?section=membership-conga</c>) so each scenario
/// cites exactly the section it owns.
/// </summary>
internal static partial class ClusterSelfTest
{
    public static readonly (string Name, Action Body)[] Sections = new (string, Action)[]
    {
        (
            "node-link-hold",
            () => NodeLinkHoldChecks.Run((ok, what) => Assert(ok, "node-link-hold: " + what))
        ),
        (
            "voxel-journal-wire",
            () =>
                VoxelJournalWireChecks.Run((ok, what) => Assert(ok, "voxel-journal-wire: " + what))
        ),
        (
            "online-report-expiry",
            () =>
                OnlineReportExpiryChecks.Run(
                    (ok, what) => Assert(ok, "online-report-expiry: " + what)
                )
        ),
        ("offline-save-sections", OfflineSaveSections),
        ("offline-solar-pivots", OfflineSolarPivots),
        ("presence-transport", PresenceTransport),
        ("entitlements", Entitlements),
        ("save-retry-policy", SaveRetryPolicyBounds),
        ("registry-hold-policy", RegistryHoldPolicyRules),
        ("voxel-replay-policy", VoxelReplayPolicyRules),
        ("voxel-carry-policy", VoxelCarryPolicyRules),
        ("fast-motion-tracker", FastMotionTrackerRules),
        ("load-after-start", LoadAfterStart),
        ("config-normalize", ConfigNormalize),
        ("trash-grace-handover", TrashGraceHandover),
        ("trash-remote-players", TrashRemotePlayers),
        ("ship-antenna-rule", ShipAntennaRule),
        ("wa-readiness", WorldAuthorityReadiness),
        ("gps-snapshot-parts", GpsSnapshotParts),
        ("save-container", SaveContainer),
        ("host-save-store", HostSaveStoreWriters),
        ("game-thread-stacks", GameThreadStacksRender),
        ("heap-watch", HeapWatchDecide),
        ("command-in-flight", CommandInFlight),
        ("contract-orphans", ContractOrphans),
        ("contract-package-time", ContractPackageTime),
        ("string-hash-collision", StringHashCollision),
        ("resync-backlog", ResyncBacklog),
        ("global-scrub", GlobalScrub),
        ("retention-deletes", RetentionDeletes),
        ("time-of-day", TimeOfDay),
        ("trash-settings", TrashSettingsRules),
        ("weather-change", WeatherChangeRules),
        ("round-trip-normalize", RoundTripNormalize),
        ("inventory-round-trip", InventoryRoundTrip),
        ("maintenance-panel-pending", MaintenancePanelPending),
        ("handover-drift", HandoverDrift),
        ("antenna-colocation-hide", AntennaColocationHide),
        ("big-grid-compare", BigGridCompare),
        ("havok-disposed-world", HavokDisposedWorld),
        ("antenna-delta", AntennaDelta),
        ("antenna-parse-alloc", AntennaParseAllocation),
        ("identity-joined-name", IdentityJoinedName),
        ("respawn-registry", RespawnRegistryRules),
        ("antenna-fastpath", AntennaFastPath),
        ("close-attached-children", CloseAttachedChildren),
        ("network-id-prefetch", NetworkIdPrefetch),
        ("network-id-lockfree", NetworkIdLockFree),
        ("lcd-texture-list", LcdTextureList), // SE-3182
        ("inventory-message-ids", InventoryMessageIds),
        ("carried-body-ids", CarriedBodyIds),
        ("keep-view", KeepView), // SE-3007
        ("keep-view-ready", KeepViewReady), // SE-3007
        ("network-id-clash", NetworkIdClash), // SE-3199
        ("leftover-components", LeftoverComponents), // SE-3137
        ("sliced-build", SlicedBuildRules), // SE-3161
        ("event-controllers", EventControllerRules), // SE-3256
        ("grid-place-wire", GridPlaceWire),
        ("suspended-client-sends", SuspendedClientSends),
        ("state-packet-size", StatePacketSize), // SE-3226
        ("state-packet-window", StatePacketWindow), // SE-3226
        ("inventory-held", InventoryHeldItems),
        ("physical-groups", PhysicalGroupRules),
        ("residual-shape", ResidualShapeRules),
        ("whole-numbers", WholeNumbers),
        ("admin-safezone-retry", AdminSafeZoneRetry),
        ("lobby-entry", LobbyEntry),
        ("lobby-respawn-departure", LobbyRespawnDeparture),
        ("block-zone-report", CheckBlockZoneReport),
        ("planet-respawn-local", PlanetRespawnLocal),
        ("teleporter-pad-links", TeleporterPadLinks),
        ("ship-storage-takes", ShipStorageTakes),
        ("ship-storage-retry", ShipStorageRetry),
        ("mod-channel-v1", ModChannelV1Rules),
        ("npc-census", NpcCensusRules),
        ("registry-token", RegistryToken),
        ("keep-loaded", KeepLoadedRules),
        ("wreck-cleanup", WreckCleanupRules),
        ("meteor-lifetime", MeteorLifetimeRules),
        ("main-thread-time", MainThreadTimeRules), // SE-3363
        ("bot-ship-cleanup", BotShipCleanupRules),
        ("drop-cap", DropCapRules),
        ("config-defaults", ConfigDefaultsRules),
        ("gps-name-cap", GpsNameCapRules), // SE-2000
        ("encounter-cap", EncounterCapRules),
        ("mod-message-to-server", ModMessageToServer),
        ("ledger-replay", LedgerReplay),
        ("character-without-identity", CharacterWithoutIdentity),
        ("store-payment-settle", StorePaymentSettle),
        ("store-payment-async", StorePaymentAsync), // SE-1525
        ("store-payment-report", StorePaymentReportOnGameThread), // SE-2647
        ("wa-outbox-stop", WaOutboxStop), // SE-2236
        ("wa-outbox-fence", WaOutboxFence), // SE-2366
        ("storage-fence", StorageFence), // SE-2446
        ("voxel-outbox-fence", VoxelOutboxFence), // SE-2445
        ("voxel-cuts", VoxelCutsRules), // SE-2849 the wait of a flip
        ("banking-unanswered", BankingUnanswered), // SE-2333
        ("admin-player-markers", AdminPlayerMarkerRules),
        ("admin-menu", AdminMenuRules),
        ("gateway-config-pull", GatewayConfigPullRules), // SE-2036
        ("unit-save-trigger", GhostGrids.QueueUnitSavesSelfTest),
        ("unit-save-order", GhostGrids.SaveOrderSelfTest),
        ("unit-save-late", GhostGrids.LateSaveSelfTest), // SE-3088
        ("closed-grid-links", ClosedGridLinksSection), // SE-3259
        ("group-links", GroupLinksSection), // SE-3407
        ("ghost-rebuild-pause", GhostGrids.RebuildPauseRules), // SE-3336
        ("stale-grant", GhostGrids.StaleGrantSelfTest), // SE-3379
        ("ghost-seats", GhostGrids.EmptySeatsRules), // SE-2955
        ("ghost-character-feed", GhostCharacters.FeedVersionRules), // SE-3032
        ("returned-pilot", ReturnedPilot), // SE-2849
        ("new-body-parts", NewBodyParts), // SE-3258
        ("seat-beside-zone", SeatBesideZone), // SE-3261
    };

    /// <summary>
    /// #1405: the WA builds its GPS snapshot from per-identity parts; the text must equal the whole-table serializer's
    /// (escaped strings, nulls, several identities, an identity without entries), and the replicas' reader accepts it.
    /// </summary>
    private static void GpsSnapshotParts()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("gps-snapshot-parts: " + message);
        }
        GpsAuthorityEntry Entry(long identity, int hash, string name, string description) =>
            new(
                identity,
                hash,
                name,
                null,
                description,
                1.5,
                -2.25,
                1e9,
                true,
                true,
                false,
                0xFF00FF00u,
                0,
                false,
                false,
                0,
                false
            );
        var entries = new[]
        {
            Entry(7, -5, "quote \" slash \\ <tag> ünï", "line\nbreak"),
            Entry(7, 3, null, ""),
            Entry(42, int.MinValue, "a", null),
            Entry(42, int.MaxValue, "b", new string('x', 300)),
        };
        string whole = GpsAuthorityCodec.WriteSnapshot(entries);
        string parts = GpsAuthorityCodec.WriteSnapshotFromParts(
            entries
                .GroupBy(x => x.IdentityId)
                .OrderBy(x => x.Key)
                .Select(x => GpsAuthorityCodec.WriteEntries(x.OrderBy(e => e.Hash)))
                .Append(string.Empty)
        );
        Check(whole == parts, "parts differ from the whole table: " + parts);
        Check(
            GpsAuthorityCodec
                .ReadSnapshot(parts)
                .Entries.SequenceEqual(entries.OrderBy(x => x.IdentityId).ThenBy(x => x.Hash)),
            "the reader round-trips the parts"
        );
        Check(
            GpsAuthorityCodec.WriteSnapshotFromParts(Array.Empty<string>())
                == GpsAuthorityCodec.WriteSnapshot(Array.Empty<GpsAuthorityEntry>()),
            "an empty table matches"
        );
    }

    /// <summary>
    /// #1318: a journaled command replayed on a replacement World Authority answers a retry of its operation id with
    /// the recorded result (the handler does not run again), a reused id with another payload is still a conflict, and
    /// the next command is numbered after the replayed order. On this node's own ledger, under a subsystem of its own.
    /// </summary>
    private static void LedgerReplay()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("ledger-replay: " + message);
        }
        const string Subsystem = "self-test-ledger-replay";
        Guid operationId = Guid.NewGuid();
        long replayed = GlobalCommandLedger.Order + 7;
        GlobalCommandLedger.Replay(
            Subsystem,
            operationId,
            "{\"amount\":5}",
            replayed,
            new GlobalCommandResult(true, "recorded", string.Empty)
        );
        GlobalCommandResult retry = GlobalCommandLedger.Execute(
            Subsystem,
            operationId,
            "{\"amount\":5}",
            () => throw new InvalidOperationException("the handler ran again"),
            out long order
        );
        Check(
            retry.Success && retry.Payload == "recorded" && order == replayed,
            "a retry gets the recorded result at the replayed order"
        );
        Check(
            !GlobalCommandLedger
                .Execute(
                    Subsystem,
                    operationId,
                    "{\"amount\":6}",
                    () => new GlobalCommandResult(true, "other", string.Empty)
                )
                .Success,
            "a reused operation id with another payload is a conflict"
        );
        GlobalCommandLedger.Execute(
            Subsystem,
            Guid.NewGuid(),
            "{}",
            () => new GlobalCommandResult(true, string.Empty, string.Empty),
            out long next
        );
        Check(next > replayed, "the next command is numbered after the replayed one");
    }

    /// <summary>
    /// DF-671: a mod message a client sends to the server reaches the node's mods whatever server id the client
    /// addressed (a Steam client through gateway-rs knows the gateway's GameServer id, not the node's), reliable and
    /// unreliable; vanilla's own recipient check still drops it, so ModMessageToServerPatch is what delivers.
    /// </summary>
    private static void ModMessageToServer()
    {
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    ModMessageToServerOnGameThread();
                }
                catch (Exception error)
                {
                    failure = error;
                }
                finally
                {
                    done.Set();
                }
            },
            "self-test mod-message-to-server"
        );
        Assert(
            done.Wait(TimeSpan.FromSeconds(30)),
            "the game thread did not run the section within 30 s"
        );
        if (failure != null)
            throw failure;
    }

    private static void ModMessageToServerOnGameThread()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("mod-message-to-server: " + message);
        }
        const ushort Channel = 65021;
        int received = 0;
        Action<byte[]> handler = _ => received++;
        ulong own = Sandbox.Game.Multiplayer.Sync.MyId,
            gameServer = own + 1;
#pragma warning disable CS0618 // the plain handler: a secure one also needs a remote sender, which a direct call has not
        Sandbox.ModAPI.MyAPIGateway.Multiplayer.RegisterMessageHandler(Channel, handler);
        try
        {
            Sandbox.ModAPI.MyModAPIHelper.MyMultiplayer.HandleMessageClient(
                Channel,
                new byte[1],
                gameServer
            );
            Check(
                received == 0,
                "vanilla's recipient check let another id through (the fixture is wrong)"
            );
            Sandbox.ModAPI.MyModAPIHelper.MyMultiplayer.ModMessageServerReliable(
                Channel,
                new byte[1],
                gameServer
            );
            Check(received == 1, "a reliable message addressed to the gateway's id was dropped");
            Sandbox.ModAPI.MyModAPIHelper.MyMultiplayer.ModMessageServerUnreliable(
                Channel,
                new byte[1],
                gameServer
            );
            Check(received == 2, "an unreliable message addressed to the gateway's id was dropped");
            Sandbox.ModAPI.MyModAPIHelper.MyMultiplayer.ModMessageServerReliable(
                Channel,
                new byte[1],
                own
            );
            Check(received == 3, "a message addressed to the node's own id was dropped");
        }
        finally
        {
            Sandbox.ModAPI.MyAPIGateway.Multiplayer.UnregisterMessageHandler(Channel, handler);
        }
#pragma warning restore CS0618
    }

    public static object Run(string section)
    {
        if (
            section != null
            && !Sections.Any(entry =>
                string.Equals(entry.Name, section, StringComparison.OrdinalIgnoreCase)
            )
        )
            throw new ArgumentException(
                $"Unknown self-test section '{section}'; known: {string.Join(", ", Sections.Select(entry => entry.Name))}"
            );
        List<string> ran = new List<string>();
        foreach ((string name, Action body) in Sections)
        {
            if (
                section != null
                && !string.Equals(name, section, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            body();
            ran.Add(name);
        }
        return new
        {
            ok = true,
            ran,
            sections = Sections.Select(entry => entry.Name).ToArray(),
        };
    }

    /// <summary>
    /// The physical groups the unit converter keeps together (PhysicalGroups.Of): rotor, piston and hinge
    /// base and top from either side, connected connectors and a landing gear with what it is locked to, joined
    /// transitively; groups in first-member order, members in input order, every entity exactly once. Pure: builders
    /// only.
    /// </summary>
    private static void PhysicalGroupRules()
    {
        MyObjectBuilder_CubeGrid Grid(long id, params MyObjectBuilder_CubeBlock[] blocks) =>
            new MyObjectBuilder_CubeGrid
            {
                EntityId = id,
                CubeBlocks = new List<MyObjectBuilder_CubeBlock>(blocks),
            };
        string Groups(params MyObjectBuilder_EntityBase[] builders)
        {
            List<List<int>> groups = PhysicalGroups.Of(builders);
            List<int> all = groups.SelectMany(x => x).OrderBy(x => x).ToList();
            string shape = string.Join("|", groups.Select(group => string.Join(",", group)));
            Assert(
                all.SequenceEqual(Enumerable.Range(0, builders.Length)),
                "every entity is in exactly one group: " + shape
            );
            return shape;
        }

        Assert(Groups() == "", "no entities, no groups");
        Assert(Groups(Grid(100), Grid(200), Grid(300)) == "0|1|2", "loose grids are groups of one");
        Assert(
            Groups(new MyObjectBuilder_Character { EntityId = 100 }, Grid(200)) == "0|1",
            "a character is a group of its own"
        );
        // Rotor: base on grid 100 names its head 21 on grid 300; grid 200 between them in the input.
        Assert(
            Groups(
                Grid(100, new MyObjectBuilder_MotorStator { EntityId = 10, TopBlockId = 21 }),
                Grid(200),
                Grid(300, new MyObjectBuilder_MotorRotor { EntityId = 21 })
            ) == "0,2|1",
            "a rotor base and its head are one group"
        );
        // The same link seen only from the head (ParentEntityId), and a piston.
        Assert(
            Groups(
                Grid(100, new MyObjectBuilder_PistonBase { EntityId = 10 }),
                Grid(200),
                Grid(300, new MyObjectBuilder_PistonTop { EntityId = 21, ParentEntityId = 10 })
            ) == "0,2|1",
            "a top that names its base joins the base's group"
        );
        Assert(
            Groups(
                Grid(100),
                Grid(
                    200,
                    new MyObjectBuilder_ShipConnector { EntityId = 20, ConnectedEntityId = 40 }
                ),
                Grid(300),
                Grid(
                    400,
                    new MyObjectBuilder_ShipConnector { EntityId = 40, ConnectedEntityId = 20 }
                )
            ) == "0|1,3|2",
            "connected connectors are one group"
        );
        // Landing gear locked to a grid by its entity id; a chain gear -> grid -> rotor -> grid.
        Assert(
            Groups(
                Grid(
                    100,
                    new MyObjectBuilder_LandingGear { EntityId = 11, AttachedEntityId = 300 }
                ),
                Grid(200),
                Grid(300, new MyObjectBuilder_MotorStator { EntityId = 31, TopBlockId = 51 }),
                Grid(400),
                Grid(500, new MyObjectBuilder_MotorRotor { EntityId = 51 })
            ) == "0,2,4|1|3",
            "a landing gear and a rotor chain form one transitive group"
        );
        // Links to ids outside the input (a grid elsewhere, a voxel) join nothing.
        Assert(
            Groups(
                Grid(
                    100,
                    new MyObjectBuilder_LandingGear { EntityId = 11, AttachedEntityId = 999 }
                ),
                Grid(200, new MyObjectBuilder_MotorStator { EntityId = 21, TopBlockId = 998 }),
                Grid(300, new MyObjectBuilder_ShipConnector { EntityId = 31 })
            ) == "0|1|2",
            "an unresolved or empty link joins nothing"
        );
    }

    /// <summary>
    /// T-0387: every default must survive its own Normalize (a read-back-and-PUT of a node's config is
    /// a no-op, not a 400), and the decimal knobs take decimals. Pure: never touches the live config.
    /// </summary>
    private static void ConfigNormalize()
    {
        foreach (string key in ClusterConfig.Keys)
        {
            string value = ClusterConfig.DefaultOf(key);
            string normalized;
            try
            {
                normalized = ClusterConfig.Normalize(key, value);
            }
            catch (ArgumentException error)
            {
                throw new InvalidOperationException(
                    "default " + key + "=" + value + " is refused: " + error.Message
                );
            }
            Assert(
                normalized == value,
                "default " + key + "=" + value + " normalizes to " + normalized
            );
        }
        // SE-2331: a comma list of Harmony ids, trimmed, blanks dropped, empty allowed.
        Assert(
            ClusterConfig.Normalize("import.stagePlainTrusted", " Performance , ,com.example.Fix ")
                == "Performance,com.example.Fix",
            "import.stagePlainTrusted does not trim its Harmony ids"
        );
        Assert(
            ClusterConfig.Normalize("import.stagePlainTrusted", "") == "",
            "import.stagePlainTrusted refused an empty list"
        );
        Assert(
            ClusterConfig.Normalize("fast.exitFraction", " 0.75 ") == "0.75",
            "decimal knob refused 0.75"
        );
        Assert(
            ClusterConfig.Normalize("fast.exitFraction", "2") == "2",
            "decimal knob refused an integer"
        );
        Assert(
            ClusterConfig.Normalize("fast.enterMps", "AUTO") == "auto",
            "fast.enterMps refused auto"
        );
        Assert(
            ClusterConfig.Normalize("fast.enterMps", "650.5") == "650.5",
            "fast.enterMps refused a number"
        );
        // Read by the gateway only; the nodes must accept the fan-out with the same integer rule.
        Assert(
            ClusterConfig.DefaultOf("rotation.lifetimeSeconds") == "7200",
            "rotation.lifetimeSeconds defaults to 7200"
        );
        Assert(
            ClusterConfig.Normalize("rotation.lifetimeSeconds", " 0 ") == "0",
            "rotation.lifetimeSeconds refused 0 (off)"
        );
        // Booleans take any case and nothing else.
        Assert(
            ClusterConfig.Normalize("physics.skipIdleWorlds", "True") == "true",
            "physics.skipIdleWorlds refused True"
        );
        foreach (
            (string key, string value) in new[]
            {
                ("fast.exitFraction", "-0.1"),
                ("fast.exitFraction", "NaN"),
                ("fast.exitFraction", "Infinity"),
                ("fast.exitFraction", "auto"),
                ("hitch.thresholdMs", "1.5"),
                ("hitch.thresholdMs", "auto"),
                ("rotation.lifetimeSeconds", "-1"),
                ("rotation.lifetimeSeconds", "7.5"),
                ("rotation.lifetimeSeconds", "off"),
                ("physics.skipIdleWorlds", "1"),
                ("physics.skipIdleWorlds", "on"),
                ("physics.skipIdleWorlds", "yes"),
            }
        )
        {
            bool refused = false;
            try
            {
                ClusterConfig.Normalize(key, value);
            }
            catch (ArgumentException)
            {
                refused = true;
            }
            Assert(refused, key + "=" + value + " must be refused");
        }
    }

    private static void TrashRemotePlayers()
    {
        // #1307: on a node without its own controlling player, only a registry player who controls something
        // makes a far grid trash - as vanilla counts only players with a controlled entity.
        var camera = new ClusterPlayerPosition(7, 0, 7, 0, 0, 0);
        var respawnScreen = new ClusterPlayerPosition(8, 76561198000000001, 0, 0, 0, 0);
        var flying = new ClusterPlayerPosition(9, 76561198000000002, 12345, 0, 0, 0);
        Assert(
            !MySessionComponentTrashPatch.HasControllingPlayer(
                Array.Empty<ClusterPlayerPosition>()
            ),
            "an empty registry counted as a controlling player"
        );
        Assert(
            !MySessionComponentTrashPatch.HasControllingPlayer(new[] { camera }),
            "a viewed camera counted as a controlling player"
        );
        Assert(
            !MySessionComponentTrashPatch.HasControllingPlayer(new[] { respawnScreen }),
            "a player on the respawn screen counted as a controlling player"
        );
        Assert(
            MySessionComponentTrashPatch.HasControllingPlayer(
                new[] { camera, respawnScreen, flying }
            ),
            "a controlling player was not counted"
        );
    }

    private static void TrashGraceHandover()
    {
        // Synthetic ids: exercise the registered capture hook and target hook without changing grids.
        long source = long.MinValue + 303,
            target = source + 1,
            next = source + 2,
            expired = source + 3;
        var hook = MySessionComponentTrashPatch.GraceHandover;
        try
        {
            MySessionComponentTrashPatch.ProtectArrivals(new[] { source }, 240);
            byte[] original = hook.Leaving(source);
            string wire = PluginHandoverService.Append(
                "network-ids",
                PluginHandoverService.Leaving(new HashSet<long> { source })
            );
            Assert(
                PluginHandoverService.Split(wire, out string states) == "network-ids"
                    && states != null,
                "registered trash grace hook did not carry the recovery expiry"
            );
            var decoded = System.Text.Json.JsonSerializer.Deserialize<
                Dictionary<string, Dictionary<string, byte[]>>
            >(states);
            byte[] carried = decoded[source.ToString()]["cluster.trash-grace"];
            Assert(original.SequenceEqual(carried), "capture changed the recovery expiry");
            MySessionComponentTrashPatch.ProtectArrival(target);
            hook.Arrived(target, carried);
            Assert(
                carried.SequenceEqual(hook.Leaving(target)),
                "arrival lost the longer recovery grace"
            );
            hook.Stayed(target);
            hook.Arrived(next, hook.Leaving(target));
            Assert(
                carried.SequenceEqual(hook.Leaving(next)),
                "another handover restarted the grace interval"
            );
            hook.Arrived(target, BitConverter.GetBytes(DateTime.UtcNow.AddSeconds(60).Ticks));
            Assert(
                carried.SequenceEqual(hook.Leaving(target)),
                "a shorter arrival cut the recovery grace"
            );
            hook.Arrived(expired, BitConverter.GetBytes(DateTime.UtcNow.AddSeconds(-1).Ticks));
            hook.Arrived(expired, null);
            hook.Arrived(expired, new byte[] { 1 });
            Assert(hook.Leaving(expired) == null, "expired or missing state renewed protection");
            hook.Left(source);
            Assert(hook.Leaving(source) == null, "committed departure retained source grace state");
        }
        finally
        {
            foreach (long id in new[] { source, target, next, expired })
                hook.Left(id);
        }
    }

    private static void WorldAuthorityReadiness()
    {
        foreach (
            string state in new[]
            {
                "Starting",
                "Registering",
                "Registered",
                "Serving",
                "Failed",
                "Empty",
            }
        )
        foreach (bool sessionReady in new[] { false, true })
        foreach (bool restored in new[] { false, true })
        foreach (bool fenced in new[] { false, true })
        {
            bool ready = ClusterRuntime.WorldAuthorityReadyToServe(
                state,
                sessionReady,
                restored,
                fenced
            );
            Assert(
                ready == (state == "Registered" && sessionReady && restored && !fenced),
                $"WA serving gate: state={state} sessionReady={sessionReady} restored={restored} fenced={fenced}"
            );
        }
    }

    // -- save container ----------------------------------------------------

    /// T-0186: the ship-antenna predicate. The ticket is about which ships keep their antenna, so the
    /// rule itself is the deliverable - and until now it was reachable only through a live MyCubeGrid
    /// and had no test at all. `assigned` is the rule Viktor chose: the UNION of occupied, a bounded
    /// grace after the pilot leaves, and under way. The two things it must NOT become are "occupied
    /// only" (which switches the antenna off exactly when a ship becomes a runaway, the failure this
    /// ticket is about) and "always on" (which gives back the receiver-set saving).
    private static void ShipAntennaRule()
    {
        const double Grace = 120.0,
            Speed = 1.0,
            Now = 1_000_000.0;
        bool W(string rule, bool occupied, double speed, double? lastOccupied) =>
            ShipAntennaService.WantedBy(rule, occupied, speed, lastOccupied, Now, Grace, Speed);
        double AgoSeconds(double s) => Now - s * 1000.0;

        // Occupied always wins, under every rule - a pilot is aboard.
        foreach (string rule in new[] { "occupied", "grace", "moving", "assigned", "off" })
            Assert(W(rule, true, 0.0, null), $"{rule}: an occupied ship keeps its antenna");

        // "occupied" is the literal rule and has the defect the ticket describes: a runaway goes dark.
        Assert(
            !W("occupied", false, 39.0, AgoSeconds(1)),
            "occupied: a moving empty ship goes dark - the T-0186 defect"
        );

        // "assigned": under way OR recently left.
        Assert(W("assigned", false, 39.0, null), "assigned: under way with nobody aboard stays on");
        Assert(
            W("assigned", false, 0.0, AgoSeconds(60)),
            "assigned: 60 s after the pilot left, still on"
        );
        Assert(
            !W("assigned", false, 0.0, AgoSeconds(180)),
            "assigned: 180 s parked and empty goes quiet"
        );
        Assert(!W("assigned", false, 0.0, null), "assigned: a never-occupied parked hull is off");
        // The boundary is the one place an off-by-one would hide, and it is exclusive.
        Assert(
            !W("assigned", false, 0.0, AgoSeconds(Grace)),
            "assigned: exactly at the grace bound is off"
        );
        Assert(
            W("assigned", false, 0.0, AgoSeconds(Grace - 0.001)),
            "assigned: just inside the grace bound is on"
        );
        // Speed is a strict threshold, so drift below it does not hold an idle hull on.
        Assert(
            !W("assigned", false, Speed, null),
            "assigned: exactly at the speed threshold is off"
        );
        Assert(
            W("assigned", false, Speed + 0.001, null),
            "assigned: just over the speed threshold is on"
        );

        // assigned is a strict superset of grace and of moving, and is NOT always-on.
        foreach (double speed in new[] { 0.0, 39.0 })
        foreach (double? last in new double?[] { null, AgoSeconds(60), AgoSeconds(180) })
        {
            if (W("grace", false, speed, last) || W("moving", false, speed, last))
                Assert(W("assigned", false, speed, last), "assigned covers grace and moving");
        }
        Assert(!W("assigned", false, 0.0, AgoSeconds(3600)), "assigned is not always-on");

        // An unknown rule must be the conservative answer, not a crash and not always-on.
        Assert(
            !W("nonsense", false, 39.0, AgoSeconds(1)),
            "an unknown rule falls back to occupied-only"
        );
    }

    /// T-0213: a character captured BOTH at top level and as a cockpit's Pilot is the state that makes
    /// the handover round-trip gate abort - the import collapses the two into one and the re-export is
    /// one entity short. The detector must fire on that and stay silent on an ordinary seated pilot,
    /// which is NOT a top-level member of its grid's partition.
    /// T-0224: recovery empties a cockpit whose pilot is already live on another node, and only that one.
    /// <summary>
    /// T-0237: a recovered stamped save WITHOUT a stamp for the home's own body. w33 2026-09-27: Pilot-028's standing
    /// body split into 73626 (save 1/1 captured at cluster time 107139813, no stamp - the home was not yet re-reported
    /// there), then boarded a ship whose partition 75485 went offline with a Final stamping the body (110255631); the
    /// start recovered the old standing copy beside the seated one. The copy is stale when the home partition's
    /// stamped copy was captured after every covered save, and kept when it is the newer one or nothing orders it.
    /// </summary>
    // T-0264: with 64k registry blocks the 75% prefetch runs every block instead of never. A failed prefetch
    // must leave the generator issuing from the quarter still left; only running out of ids may throw.
    private static void NetworkIdPrefetch()
    {
        int calls = 0;
        NetworkIdRangeGenerator failing = new NetworkIdRangeGenerator(
            new NetworkIdBlock(1, 64),
            () =>
                ++calls == 1
                    ? throw new InvalidOperationException("registry unavailable")
                    : new NetworkIdBlock(101, 164)
        );
        List<uint> issued = Enumerable.Range(0, 65).Select(_ => failing.NextId()).ToList();
        Assert(
            issued.Take(64).SequenceEqual(Enumerable.Range(1, 64).Select(x => (uint)x)),
            "a failed prefetch keeps issuing the current block"
        );
        Assert(
            issued[64] == 101 && calls == 2,
            "running out allocates the next block: last=" + issued[64] + " calls=" + calls
        );

        int prefetches = 0;
        uint next = 1;
        NetworkIdRangeGenerator healthy = new NetworkIdRangeGenerator(
            new NetworkIdBlock(next, next + 63),
            () =>
            {
                prefetches++;
                next += 100;
                return new NetworkIdBlock(next, next + 63);
            }
        );
        List<uint> ids = Enumerable.Range(0, 64 * 3).Select(_ => healthy.NextId()).ToList();
        Assert(
            prefetches == 3
                && ids.Distinct().Count() == ids.Count
                && ids[64] == 101
                && ids[128] == 201,
            "prefetch hands over block to block: prefetches="
                + prefetches
                + " ids[64]="
                + ids[64]
                + " ids[128]="
                + ids[128]
        );

        // T-0268: the forced prefetch draws one block now, a second call draws nothing, and the ids run on
        // into the forced block without another allocation at 75%.
        int forcedCalls = 0;
        NetworkIdRangeGenerator forced = new NetworkIdRangeGenerator(
            new NetworkIdBlock(1, 64),
            () =>
            {
                forcedCalls++;
                return new NetworkIdBlock(
                    (uint)(100 * forcedCalls + 1),
                    (uint)(100 * forcedCalls + 64)
                );
            }
        );
        forced.NextId();
        NetworkIdBlock? first = forced.PrefetchNow();
        NetworkIdBlock? second = forced.PrefetchNow();
        List<uint> after = Enumerable.Range(0, 64).Select(_ => forced.NextId()).ToList();
        Assert(
            first is { Start: 101 } && second == null && forcedCalls == 1 && after[63] == 101,
            "forced prefetch draws once and is used next: first="
                + first?.Start
                + " second="
                + second?.Start
                + " calls="
                + forcedCalls
                + " next="
                + after[63]
        );
    }

    /// <summary>
    /// T-0265: the per-client inventory delta counters travel with the client's view. The codec carries them
    /// (and still reads a state written without them), and the target's fresh counter is raised to the source's.
    /// </summary>
    /// <summary>
    /// SE-2228: a source holds its sends to a client from the capture's Prune on. Every way the handover can end for that
    /// client lifts the hold for that client only: Resume (rolled back), Finish (released), and the client leaving the
    /// node, which is also how a client held through a link loss (SE-2197) ends when its hold window runs out.
    /// </summary>
    /// <summary>SE-3226: a full packet of states, relayed to a client, is one unreliable packet on the node link.</summary>
    private static void StatePacketSize()
    {
        const int link = 1023;
        int payload = StateSyncSizePatch.Payload(1190, link - NodeLinkCodec.RelayHeader);
        byte[] frame = NodeLinkCodec.Write(
            NodeLinkMessage.Relay,
            1,
            2,
            new byte[payload + StateSyncSizePatch.GameHeader],
            payload + StateSyncSizePatch.GameHeader
        );
        Assert(frame.Length == link, $"the frame has {frame.Length} bytes, the link takes {link}");
        Assert(StateSyncSizePatch.Payload(1190, 0) == 1190, "without a link the game's size stays");
        Assert(StateSyncSizePatch.Payload(1190, 1400) == 1190, "a larger link changes nothing");
    }

    /// <summary>SE-3226: no more states for a client with so many packets under way that their numbers would come round.
    /// The game stopped only at exactly 249.</summary>
    private static void StatePacketWindow()
    {
        var client = (VRage.Network.MyClient)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                typeof(VRage.Network.MyClient)
            );
        foreach (byte answered in new byte[] { 0, 100, 250 })
        foreach (
            (int underWay, bool sends) in new[]
            {
                (0, true),
                (199, true),
                (200, false),
                (249, false),
                (251, false),
            }
        )
        {
            client.m_waitingForReset = false;
            client.m_lastReceivedAckId = answered;
            client.m_stateSyncPacketId = (byte)(answered + underWay);
            Assert(
                client.IsAckAvailable() == sends && !client.m_waitingForReset,
                $"{underWay} packets under way after {answered}: {(sends ? "sends" : "waits")}"
            );
        }

        var window = new StateSyncWindowPatch.Window();
        for (int id = 0; id < 256; id++)
            window.Sent((byte)id, 1000);
        for (int id = 0; id < 256; id++)
            if (id is not (255 or 0 or 1))
                window.Answered((byte)id);
        foreach (
            (byte last, int after, byte next, string why) in new[]
            {
                ((byte)254, 600, (byte)1, "numbers whose answer can still come are left out"),
                ((byte)10, 600, (byte)10, "answered numbers are used again"),
                (
                    (byte)254,
                    StateSyncWindowPatch.LateMilliseconds,
                    (byte)254,
                    "and so are those that nobody waits for any more"
                ),
            }
        )
        {
            byte at = last;
            Assert(window.Next(ref at, 100, 1000 + after) && at == next, why);
        }
        for (int id = 0; id < 256; id++)
            window.Sent((byte)id, 1000);
        byte none = 10;
        Assert(
            !window.Next(ref none, 0, 1600) && none == 10,
            "no packet when all numbers wait for an answer"
        );

        // A client that stands still: the last numbers by turns, and none twice within the five that it remembers.
        byte[] turns = Enumerable.Range(0, 32).Select(_ => (byte)(window.Again(3) + 1)).ToArray();
        Assert(
            turns.Take(16).Distinct().Count() == 16
                && turns.Take(16).SequenceEqual(turns.Skip(16))
                && turns.All(each => (byte)(3 - each) < 16),
            "empty packets go on with the last 16 numbers"
        );
        byte free = (byte)(turns[^1] - 1);
        Assert(
            window.Next(ref free, 0, 1600) && (byte)(free + 1) == turns[^1],
            "although they wait for an answer"
        );

        window = new StateSyncWindowPatch.Window();
        long now = 1000;
        bool Answers(byte newest, int apart)
        {
            now += apart;
            return window.GivesUp(newest, true, now);
        }
        Assert(
            Enumerable.Range(0, 29 * 60).All(_ => !Answers(7, 1000 / 60)),
            "a client can take 29 s to get to what is under way"
        );
        Assert(!Answers(7, 60000), "a client that stood still for a minute isn't given up on");
        Assert(!Answers(8, 1000), "an answer to one of them starts it anew");
        Assert(
            Enumerable.Range(0, 29).All(_ => !Answers(8, 1000)) && Answers(8, 1000),
            "after 30 s of answers to nothing under way it is all sent again"
        );
        foreach (int still in new[] { 1, 12, 40 })
            StandsStill(still);
    }

    /// <summary>SE-3226: 420 packets a second to a client 300 ms away that reads nothing for some seconds and then all at
    /// once. The numbers it hasn't answered yet must not come again, except in empty packets.</summary>
    private static void StandsStill(int seconds)
    {
        const int Frame = 16,
            Way = 150;
        var window = new StateSyncWindowPatch.Window();
        byte sent = 0,
            newest = 0;
        long lastSent = 0;
        int states = 0;
        Queue<(long At, byte Id)> there = new(),
            back = new();
        HashSet<byte> open = new(); // numbers of packets with states that weren't answered
        bool Send(long now, bool empty)
        {
            byte last = sent;
            bool again =
                empty && StateSyncWindowPatch.UnderWay(sent, newest) >= StateSyncWindowPatch.Most;
            if (again)
                sent = window.Again(sent);
            if (!window.Next(ref sent, newest, now))
                return false;
            byte id = ++sent;
            Assert(!open.Contains(id), $"number {id} is still under way ({seconds} s)");
            if (!empty)
                open.Add(id);
            window.Sent(id, now);
            there.Enqueue((now + Way, id));
            lastSent = now;
            if (again)
                sent = last;
            return true;
        }
        long from = 5000,
            until = from + seconds * 1000,
            end = until + 2000;
        for (long now = 1000; now < end; now += Frame)
        {
            while (back.TryPeek(out var answer) && answer.At <= now)
            {
                back.Dequeue();
                window.Answered(answer.Id);
                open.Remove(answer.Id);
                newest = answer.Id;
            }
            if (StateSyncWindowPatch.UnderWay(sent, newest) < StateSyncWindowPatch.Limit)
                for (int i = 0; i < 7 && Send(now, empty: false); i++)
                    states += now >= until ? 1 : 0;
            else if (now - lastSent > 400)
                Send(now, empty: true);
            if (now < from || now >= until)
                while (there.TryPeek(out (long At, byte Id) packet) && packet.At <= now)
                    back.Enqueue((now + Way, there.Dequeue().Id));
        }
        Assert(
            states > 500,
            $"after {seconds} s without reading it goes on: {states} packets in 2 s"
        );
    }

    private static void SuspendedClientSends()
    {
        var server = (VRage.Network.MyReplicationServer)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                typeof(VRage.Network.MyReplicationServer)
            );
        typeof(VRage.Network.MyReplicationServer)
            .GetField(
                "m_clientStates",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
            )
            .SetValue(
                server,
                new System.Collections.Concurrent.ConcurrentDictionary<
                    VRage.Network.Endpoint,
                    VRage.Network.MyClient
                >()
            );
        var player = new VRage.Network.Endpoint(76561199500022280UL, 0);
        var other = new VRage.Network.Endpoint(76561199500022281UL, 0);
        Assert(
            !ReplicationClientViewPatch.IsSuspended(server, player),
            "a client is not held before a capture"
        );
        ReplicationClientViewPatch.SuspendForSelfTest(server, other);

        ReplicationClientViewPatch.SuspendForSelfTest(server, player);
        Assert(ReplicationClientViewPatch.IsSuspended(server, player), "the capture holds it");
        ReplicationClientViewPatch.Resume(server, player);
        Assert(
            !ReplicationClientViewPatch.IsSuspended(server, player),
            "a rollback (Resume) lifts the hold"
        );

        ReplicationClientViewPatch.SuspendForSelfTest(server, player);
        ReplicationClientViewPatch.Finish(server, player);
        Assert(
            !ReplicationClientViewPatch.IsSuspended(server, player),
            "a release (Finish) lifts the hold"
        );

        ReplicationClientViewPatch.SuspendForSelfTest(server, player);
        SuspendedClientRemovePatch.Postfix(server, player);
        Assert(
            !ReplicationClientViewPatch.IsSuspended(server, player),
            "the client leaving the node (RemoveClient, a link-loss hold that ran out) lifts the hold"
        );
        Assert(
            ReplicationClientViewPatch.IsSuspended(server, other),
            "another client's hold is untouched by all of that"
        );

        // SE-3226: its view went to another node, and it is still connected here.
        var leaving = (VRage.Network.MyClient)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                typeof(VRage.Network.MyClient)
            );
        server.m_clientStates[player] = leaving;
        Assert(
            !ReplicationClientViewPatch.IsSuspended(server, player),
            "a joining client isn't held"
        );
        ReplicationClientViewPatch.SuspendForSelfTest(server, player);
        ReplicationClientViewPatch.Finish(server, player);
        Assert(
            ReplicationClientViewPatch.IsSuspended(server, player),
            "a client that left gets no packets with the next node's numbers"
        );
        leaving.IsReady = true;
        Assert(
            !ReplicationClientViewPatch.IsSuspended(server, player),
            "a client that came back gets them again"
        );
        ReplicationClientViewPatch.Finish(server, other);
    }

    private static void CarriedBodyIds()
    {
        Dictionary<string, uint[]> theirs = new() { ["7"] = [11, 12], ["7/a;b:c"] = [13] };
        Dictionary<string, uint[]> read = CarriedBody.Read(CarriedBody.Write(theirs));
        Assert(
            read.Count == 2
                && read["7"].SequenceEqual(theirs["7"])
                && read["7/a;b:c"].SequenceEqual(theirs["7/a;b:c"]),
            "a body's ids survive the wire"
        );
        Dictionary<string, uint[]> ours = new() { ["7"] = [21, 22], ["7/a;b:c"] = [23] };
        Assert(CarriedBody.Mismatch(ours, theirs, _ => false) == null, "equal bodies line up");
        Assert(CarriedBody.Mismatch(null, theirs, _ => false) != null, "no body here");
        Assert(CarriedBody.Floats(true, 9.8f), "a jetpack holds the body up");
        Assert(CarriedBody.Floats(false, 0f), "no natural gravity pulls it down");
        Assert(!CarriedBody.Floats(false, 9.8f), "it would sink through the missing floor");
        Assert(CarriedBody.Mismatch(ours, theirs, id => id == 13) != null, "a taken id");
        ours["7"] = [21];
        Assert(CarriedBody.Mismatch(ours, theirs, _ => false) != null, "a state group less");
        ours["7"] = [21, 22];
        ours["7/d"] = [24];
        Assert(
            CarriedBody.Mismatch(ours, theirs, _ => false) == null,
            "a part the client never had"
        );
        theirs["7/e"] = [14];
        Assert(CarriedBody.Mismatch(ours, theirs, _ => false) != null, "a replicable more there");
    }

    /// <summary>
    /// SE-3007: a client's message that it has an object is taken as soon as the whole stream is out, and for everything
    /// without a stream. The stream is the game's own, of 3 MB, which the game cuts into three parts.
    /// </summary>
    private static void KeepViewReady()
    {
        static object New(Type type) =>
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        static T With<T>(string field, object value)
        {
            object made = New(typeof(T));
            AccessTools.Field(typeof(T), field).SetValue(made, value);
            return (T)made;
        }
        var endpoint = new Endpoint(76561199500022280UL, 0);
        var server = With<MyReplicationServer>(
            "m_replicableGroups",
            new Dictionary<IMyReplicable, List<IMyStateGroup>>()
        );
        var client = With<MyClient>(
            "Replicables",
            new VRage.Collections.MyConcurrentDictionary<IMyReplicable, MyReplicableClientData>()
        );

        // As AddClientReplicable does; "sends" is false for an object the game sends whole, a split grid for example.
        MyStreamingEntityStateGroup<T> Add<T>(IMyReplicable obj, bool sends = true)
            where T : IMyStreamableReplicable
        {
            var group = new MyStreamingEntityStateGroup<T>(default, obj);
            if (sends)
                group.m_clientStreamData = new() { [endpoint] = new() };
            server.m_replicableGroups[obj] = new List<IMyStateGroup> { group };
            client.Replicables[obj] = new MyReplicableClientData();
            client.PendingReplicables++;
            return group;
        }
        bool Takes(IMyReplicable obj) => KeptView.TakesReady(server, client, endpoint, obj);
        // SE-3139: whether the client can be showing it, so that the next node is to remove it.
        bool Shows(IMyReplicable obj) => KeptView.SentWhole(server, client, endpoint, obj);

        void Streams<T>(IMyReplicable obj, int bytes, int parts)
            where T : IMyStreamableReplicable
        {
            string what = $"{typeof(T).Name}, {bytes} bytes: ";
            MyStreamingEntityStateGroup<T> group = Add<T>(obj);
            Assert(!Takes(obj), what + "nothing is sent, the message is about an earlier copy");
            Assert(!Shows(obj), what + "nothing is sent, so the client can't be showing it");
            var data = group.m_clientStreamData[endpoint];
            data.CreatingData = true;
            Assert(!Takes(obj), what + "the stream is being written");
            byte[] content = new byte[bytes];
            new Random(1).NextBytes(content);
            var whole = new VRage.Library.Collections.BitStream();
            whole.ResetWrite();
            whole.WriteBytes(content, 0, bytes);
            group.WriteClientData(whole, data);
            for (byte packet = 0; packet < parts; packet++)
            {
                Assert(!Takes(obj), what + $"{packet} of {parts} parts are sent");
                Assert(!Shows(obj), what + $"not to be seen with {packet} of {parts} parts");
                Send(packet);
                // The client's answer to the last part can come together with the message.
                Assert(Takes(obj) == (packet == parts - 1), what + "taken with the last part");
                data.LastSent = null;
            }
            Assert(Takes(obj), what + "all is sent and answered");
            Assert(Shows(obj), what + "all is sent, the client may be showing it");
            foreach (var part in data.SendPackets.Values.ToArray())
                data.FailedIncompletePackets.Add(part);
            Assert(Takes(obj), what + "parts are to be sent again");
            Send(100);
            Assert(Takes(obj), what + "a part was sent again");

            void Send(byte packet)
            {
                var sent = new VRage.Library.Collections.BitStream();
                sent.ResetWrite();
                group.ProcessWrite(int.MaxValue, sent, endpoint, packet, null);
                Assert(sent.BitPosition > 1000, what + "a part went out");
                sent.Dispose();
            }
        }
        Streams<MyCubeGridReplicable>(new MyCubeGridReplicable(), 3_000_000, 3);
        Streams<MyCubeGridReplicable>(new MyCubeGridReplicable(), 5_000, 1);
        Streams<MyVoxelReplicable>(new MyVoxelReplicable(), 3_000_000, 3);

        var split = new MyCubeGridReplicable();
        Add<MyCubeGridReplicable>(split, sends: false);
        Assert(Takes(split), "a grid that isn't streamed");
        var body = new MyCharacterReplicable();
        client.Replicables[body] = new MyReplicableClientData();
        Assert(Takes(body), "an object without state groups");
        server.m_replicableGroups[body] = new List<IMyStateGroup>
        {
            (IMyStateGroup)New(typeof(MyPropertySyncStateGroup)),
        };
        Assert(Takes(body), "an object with other state groups only");
        Assert(Takes(new MyCubeGridReplicable()), "one the client doesn't have is the game's");
        Assert(!Shows(new MyCubeGridReplicable()), "one the client was never given");

        // The client kept its copy and this one was taken over: nobody waits, and the count stays right.
        var kept = new MyCubeGridReplicable();
        var stream = Add<MyCubeGridReplicable>(kept);
        client.Replicables[kept].IsPending = false;
        client.PendingReplicables = 5;
        Assert(Takes(kept) && client.PendingReplicables == 6, "a late message for a kept copy");
        Assert(ReplicationClientViewPatch.MarkStreamed(stream, endpoint), "marked as streamed");
        client.Replicables[kept].IsPending = true;
        Assert(
            Takes(kept) && client.PendingReplicables == 6,
            "a stream that is marked as sent holds nothing up"
        );
    }

    private static void KeepView()
    {
        ulong grid = StableNetworkIds.KeyOfGrid(42);
        uint id = StableNetworkIds.IdOf(grid);
        Assert(
            id == StableNetworkIds.IdOf(StableNetworkIds.KeyOfGrid(42)),
            "the same id each time"
        );
        Assert(
            Enumerable
                .Range(0, 10000)
                .All(i => StableNetworkIds.IdOf(StableNetworkIds.KeyOfGrid(i + 1)) >= 1u << 28),
            "above every id the Registry hands out"
        );
        Assert(
            StableNetworkIds.GroupKey(grid, 0) != StableNetworkIds.GroupKey(grid, 1),
            "a state group has its own id"
        );

        static GridBlocks Blocks(params (Vector3I, uint)[] blocks)
        {
            GridBlocks all = new() { Grid = 42 };
            foreach ((Vector3I at, uint hash) in blocks)
                all.Add(at, hash);
            return all;
        }
        GridBlocks had = Blocks(
            (new Vector3I(0, 0, 0), 0x10001),
            (new Vector3I(-3, 0, 0), 0x20001),
            (new Vector3I(2, 0, 0), 0x30001),
            (new Vector3I(3, 0, 0), 0x40001)
        );
        GridBlocks now = Blocks(
            (new Vector3I(3, 0, 0), 0x50001),
            (new Vector3I(-3, 0, 0), 0x20002),
            (new Vector3I(0, 0, 0), 0x10001),
            (new Vector3I(4, 0, 0), 0x60001)
        );
        List<Vector3I> remove = new(),
            build = new(),
            change = new();
        Assert(GridBlocks.Compare(had, now, remove, build, change), "few enough to send");
        Assert(
            remove.ToHashSet().SetEquals([new Vector3I(2, 0, 0), new Vector3I(3, 0, 0)])
                && build.ToHashSet().SetEquals([new Vector3I(3, 0, 0), new Vector3I(4, 0, 0)])
                && change.SequenceEqual([new Vector3I(-3, 0, 0)]),
            "removed, replaced, new and changed blocks"
        );
        GridBlocks shuffled = Blocks(had.Blocks.AsEnumerable().Reverse().ToArray());
        Assert(shuffled.Sum == had.Sum, "the order of the blocks doesn't matter");
        shuffled.Blocks = null;
        Assert(GridBlocks.Compare(shuffled, had, remove, build, change), "equal without the list");
        Assert(!GridBlocks.Compare(shuffled, now, remove, build, change), "unequal without it");
        // SE-3116: off and built again, damaged and repaired: the grid is as it was, and the client has to be told.
        GridBlocks shown = had.Own();
        shown.Show(new Vector3I(2, 0, 0), null);
        shown.Show(new Vector3I(-3, 0, 0), 0x20002);
        shown.Show(new Vector3I(9, 0, 0), null);
        remove.Clear();
        build.Clear();
        change.Clear();
        Assert(
            GridBlocks.Compare(shown.Current(), had, remove, build, change)
                && remove.Count == 0
                && build.SequenceEqual([new Vector3I(2, 0, 0)])
                && change.SequenceEqual([new Vector3I(-3, 0, 0)]),
            "what the client was shown meanwhile"
        );
        Assert(had.Current().Sum == had.Sum && had.Count == 4, "the shared list stays");
        // SE-3117: a station that broke apart isn't sent again, however much it lost.
        GridBlocks whole = new GridBlocks();
        for (int x = 0; x < 20_000; x++)
            whole.Add(new Vector3I(x, 0, 0), 0x10001);
        remove.Clear();
        build.Clear();
        change.Clear();
        Assert(
            GridBlocks.Compare(
                whole,
                Blocks((new Vector3I(0, 0, 0), 0x10001)),
                remove,
                build,
                change
            )
                && remove.Count == 19_999
                && build.Count + change.Count == 0,
            "blocks that are only gone don't count as too many"
        );
        Assert(
            !GridBlocks.Compare(
                Blocks((new Vector3I(0, 0, 0), 0x10001)),
                whole,
                new List<Vector3I>(),
                new List<Vector3I>(),
                new List<Vector3I>()
            ),
            "too many blocks to build"
        );
        // What is gone stays on the client until the pieces took theirs, what was replaced goes at once.
        GridBlocks split = had.Own();
        GridBlocks.Changes changes = new GridBlocks.Changes();
        changes.Remove.AddRange([new(0, 0, 0), new(2, 0, 0), new(3, 0, 0)]);
        changes.Build.Add(new Vector3I(3, 0, 0));
        split.LeaveRest(changes);
        split.Show(new Vector3I(2, 0, 0), null);
        Assert(
            changes.Remove.SequenceEqual([new Vector3I(3, 0, 0)])
                && split.RestLeft().Select(one => one.At).SequenceEqual([new Vector3I(0, 0, 0)]),
            "the rest of a station that broke apart"
        );
        // A new block may need the place of a gone one that the client still has, so it doesn't count as one it got.
        // Nor does one of which it got a change only.
        split.SplitMs = 1;
        split.Sent(new Vector3I(0, 1, 0), 0x60001, built: true);
        split.Sent(new Vector3I(0, 1, 0), 0x60002);
        split.Sent(new Vector3I(-3, 0, 0), 0x20003);
        List<Vector3I> fresh = split.NewSince(
            Blocks((new Vector3I(0, 1, 0), 0x60002), (new Vector3I(-3, 0, 0), 0x20003))
        );
        Assert(
            fresh.SequenceEqual([new Vector3I(0, 1, 0)])
                && split.MayHave(new Vector3I(0, 1, 0), 0x60002)
                && !split.MayHave(new Vector3I(0, 1, 0), 0x70001)
                && split.Current().Blocks.Contains((new Vector3I(-3, 0, 0), 0x20003)),
            "a block that was built before the rest went is sent again"
        );
        split.SplitMs = 0;
        split.Sent(new Vector3I(0, 1, 0), 0x60002);
        Assert(!split.Has(new Vector3I(0, 1, 0), 0x60002), "a change of a block it doesn't have");
        split.Sent(new Vector3I(0, 1, 0), 0x60001, built: true);
        split.Sent(new Vector3I(0, 1, 0), 0x60002);
        Assert(
            split.Current().Blocks.Contains((new Vector3I(0, 1, 0), 0x60002)),
            "a new block, and its change"
        );

        // SE-3117: which blocks of a piece the client still has in its copy of the grid that broke apart.
        GridBlocks broken = new() { Grid = 1 };
        broken.Add(new Vector3I(0, 0, 0), 0x10001);
        broken.Add(new Vector3I(1, 0, 0), 0x20001);
        broken.Add(new Vector3I(2, 0, 0), 0x30001);
        Assert(
            broken.Has(new Vector3I(1, 0, 0), 0x20001)
                && broken.Has(new Vector3I(1, 0, 0), 0x20777)
                && !broken.Has(new Vector3I(1, 0, 0), 0x30001)
                && !broken.Has(new Vector3I(3, 0, 0), 0x20001),
            "a block of the piece by its place and id, damaged or not"
        );
        broken.Show(new Vector3I(1, 0, 0), null);
        broken.Show(new Vector3I(2, 0, 0), 0x40001);
        broken.Show(new Vector3I(3, 0, 0), 0x50001);
        Assert(
            broken.Has(new Vector3I(0, 0, 0), 0x10001)
                && !broken.Has(new Vector3I(1, 0, 0), 0x20001)
                && !broken.Has(new Vector3I(2, 0, 0), 0x30001)
                && broken.Has(new Vector3I(2, 0, 0), 0x40001)
                && broken.Has(new Vector3I(3, 0, 0), 0x50001),
            "with what the client was sent since: a block goes from its copy once"
        );
        Assert(
            broken
                .Gone(at => at.X == 0)
                .Order(Comparer<Vector3I>.Create((a, b) => a.X - b.X))
                .SequenceEqual([new Vector3I(2, 0, 0), new Vector3I(3, 0, 0)]),
            "what is in no piece, once"
        );
        Assert(
            !new GridBlocks { Grid = 1, Blocks = null }.Has(new Vector3I(0, 0, 0), 0x10001),
            "a copy without a list says nothing"
        );

        // SE-3111: messages to a client that leaves with unconfirmed parts, over all its grids: a removal for each such part
        // of a grid that stays, and one for a grid that goes.
        static (int Stay, int Messages) Leaves(params int[] open)
        {
            bool[] stays = KeptView.FewestRemovals(open);
            return (
                stays.Count(x => x),
                open.Where((parts, i) => stays[i]).Sum() + stays.Count(x => !x)
            );
        }
        Assert(Leaves(19_000, 0, 3, 0) == (3, 4), "one huge grid goes, the others stay");
        Assert(Leaves(1000) == (1, 1000) && Leaves(1001) == (0, 1), "the limit itself");
        Assert(
            Leaves(Enumerable.Repeat(85, 56).ToArray()) == (11, 935 + 45),
            "many small grids count together"
        );
        Assert(
            Leaves(Enumerable.Range(0, 300).Select(i => i % 3 == 0 ? 0 : 400).ToArray())
                == (102, 800 + 198),
            "confirmed grids stay whatever the others have"
        );
        Assert(Leaves() == (0, 0), "no grids");

        // A property's stamp as a client gets it: from one node, then from the next one.
        static MyTimeSpan Received(MyTimeSpan sent) =>
            MyTimeSpan.FromMilliseconds(sent.Milliseconds);
        Assert(
            Enumerable
                .Range(1, 100_000)
                .Select(i => MyTimeSpan.FromTicks(i * 7_654_321_987L))
                .All(sent => Received(KeptView.NewerThan(sent.Milliseconds)) >= Received(sent)),
            "the client takes the next node's value of a property"
        );

        had.Names = new() { [new Vector3I(0, 0, 0)] = 1, [new Vector3I(-3, 0, 0)] = 2 };
        Dictionary<Vector3I, uint> current = new()
        {
            [new Vector3I(0, 0, 0)] = 1,
            [new Vector3I(-3, 0, 0)] = 3,
            [new Vector3I(4, 0, 0)] = 4,
        };
        List<Vector3I> Renamed(GridBlocks client) =>
            GridBlocks.Renamed(
                client.Names,
                at => current.TryGetValue(at, out uint hash) ? hash : null
            );
        Assert(
            Renamed(had).SequenceEqual([new Vector3I(-3, 0, 0)]),
            "a changed text, and not that of a block that is built with it"
        );
        GridBlocks withGhost = had.Own();
        withGhost.Show(new Vector3I(0, 0, 0), null);
        withGhost.Show(new Vector3I(-3, 0, 0), 5);
        withGhost.Show(new Vector3I(4, 0, 0), 6, 3);
        Assert(
            Renamed(withGhost.Current())
                .OrderBy(at => at.X)
                .SequenceEqual([new Vector3I(-3, 0, 0), new Vector3I(4, 0, 0)]),
            "a hit block keeps its old text, one that a ghost showed has the ghost's"
        );

        string[] texts = ["", "a", "abcd", "abce", "abcda", "abcdb", "abcd\0"];
        Assert(
            texts.Select(text => BlockTexts.HashOf([text])).Distinct().Count() == texts.Length
                && BlockTexts.HashOf(["ab", "c"]) != BlockTexts.HashOf(["a", "bc"])
                && BlockTexts.HashOf([new string('x', 9)]) == BlockTexts.HashOf(["xxxxxxxxx"]),
            "texts by their content"
        );

        ClientHandoverState state = new();
        state.Replicables.Add(new ClientReplicableState { NetworkId = 7 });
        state.Replicables.Add(
            new ClientReplicableState
            {
                NetworkId = id,
                Key = grid,
                RootKey = grid,
                Groups = 4,
            }
        );
        state.Replicables.Add(
            new ClientReplicableState
            {
                NetworkId = id + 1,
                Key = 99,
                RootKey = grid,
                Groups = 2,
                IsBody = true,
                Identity = 77,
                Stamp = 12.5,
            }
        );
        state.Replicables.Add(
            new ClientReplicableState
            {
                NetworkId = 8,
                Key = 100,
                IsLoose = true,
            }
        );
        state.Replicables.Add(
            new ClientReplicableState
            {
                NetworkId = 9,
                Key = 101,
                IsZone = true,
                Stamp = StableNetworkIds.HashOf("settings") >> 11,
            }
        );
        state.Replicables.Add(
            new ClientReplicableState
            {
                NetworkId = 10,
                Key = 102,
                RootKey = 102,
                Groups = ClientReplicableState.NotConfirmed,
            }
        );
        state.Grids.Add(had);
        ClientHandoverState read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(state));
        Assert(
            read.Replicables[0].Key == 0
                && read.Replicables[1]
                    is { Key: var root, RootKey: var own, Groups: 4, IsBody: false }
                && root == grid
                && own == grid
                && read.Replicables[2]
                    is {
                        Key: 99,
                        RootKey: var above,
                        Groups: 2,
                        IsBody: true,
                        Identity: 77,
                        Stamp: 12.5
                    }
                && above == grid,
            "what the client keeps survives the codec"
        );
        Assert(
            read.Replicables[3] is { Key: 100, IsLoose: true, IsZone: false, IsBody: false }
                && read.Replicables[4] is { Key: 101, IsZone: true, IsLoose: false } zone
                && zone.Stamp == StableNetworkIds.HashOf("settings") >> 11,
            "a loose object and a zone with the hash of its settings survive the codec"
        );
        Assert(
            read.Replicables.Where(one => one.IsUnconfirmed).Select(one => one.NetworkId).Single()
                == 10,
            "a grid that the client may have only in part is marked, and no other"
        );
        // SE-3241
        ulong own0 = StableNetworkIds.KeyOfGrid(4711);
        state.Replicables.Add(
            new ClientReplicableState
            {
                NetworkId = StableNetworkIds.IdOf(own0),
                Key = own0,
                RootKey = own0,
            }
        );
        state.Replicables[^1].InventoryMessageIds.AddRange([5u, 6u]);
        byte[] small = ClientHandoverCodec.WriteSmall(state);
        string encoded = ClientHandoverCodec.Write(state);
        Assert(
            ClientHandoverCodec.Write(ClientHandoverCodec.Read(small))
                == ClientHandoverCodec.Write(ClientHandoverCodec.Read(encoded)),
            "the small form says the same"
        );
        ClientHandoverState again = ClientHandoverCodec.Read(small);
        JsonSerializerOptions fields = new() { IncludeFields = true };
        string[] Rows(ClientHandoverState of) =>
            of.Replicables.Select(one => JsonSerializer.Serialize(one, fields)).ToArray();
        Assert(
            Rows(again).SequenceEqual(Rows(ClientHandoverCodec.Read(encoded)))
                && again
                    .Replicables.Select(one => one.NetworkId)
                    .SequenceEqual(state.Replicables.Select(one => one.NetworkId))
                && ClientHandoverCodec.IdsOf(again) == ClientHandoverCodec.IdsOf(state)
                && again.Replicables.Count(one =>
                    one.Key != 0 && one.NetworkId != StableNetworkIds.IdOf(one.Key)
                ) > 1,
            "field by field: ids that follow from the key, and those of a clash or from before"
        );
        // Its own id is taken by the grid above.
        state.Replicables.Add(
            new ClientReplicableState
            {
                NetworkId = 12,
                Key = own0,
                RootKey = own0,
            }
        );
        Assert(
            ClientHandoverCodec
                .Read(ClientHandoverCodec.WriteSmall(state))
                .Replicables[^1]
                .NetworkId == 12,
            "an object that had to take another id keeps it"
        );
        state.Replicables.RemoveAt(state.Replicables.Count - 1);
        Assert(ViewTransfers.SelfTest(), "a view is held for one change, and adopted once");
        state.Replicables.Add(state.Replicables[^1]);
        try
        {
            ClientHandoverCodec.Read(ClientHandoverCodec.WriteSmall(state));
            Assert(false, "an id that is there twice is refused in the small form too");
        }
        catch (System.IO.InvalidDataException) { }
        state.Replicables.RemoveRange(state.Replicables.Count - 2, 2);
        // SE-3200
        state.Replicables[1].IsOpen = true;
        (state.ReadyLog, state.ReadyAt, state.Doubtful) = (ulong.MaxValue, 5, [3, 4]);
        read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(state));
        Assert(
            read is { ReadyLog: ulong.MaxValue, ReadyAt: 5 }
                && read.Doubtful.SequenceEqual([3u, 4u])
                && read.Replicables.Select(one => one.IsOpen)
                    .SequenceEqual(state.Replicables.Select(one => one.IsOpen)),
            "what the client has not confirmed, and the last message the node handled"
        );
        uint[] latest = [11, 12, 13];
        Assert(
            KeptView.Later(latest, last: 9, handled: 7).SequenceEqual([12u, 13u])
                && KeptView.Later(latest, last: 9, handled: 9).Length == 0
                && KeptView.Later(latest, last: 9, handled: 10).Length == 0
                && KeptView.Later(latest, last: 9, handled: 1).SequenceEqual(latest),
            "a message that the old node has handled can be about an earlier copy"
        );
        Assert(
            KeptView.DoubtEnds(),
            "an object is in doubt until the client confirms something sent after the removal"
        );
        Assert(
            KeptView.TakesConfirmed(),
            "a grid with its confirmed part, no other; nothing for a while: never loaded"
        );
        Assert(
            KeptView.WaitsForFetches(),
            "what hangs under a grid that is still to be fetched is held longer, up to a limit, nothing else"
        );
        Assert(
            KeptView.TakesTurns(),
            "unconfirmed grids are replaced one at a time, and one that doesn't get out doesn't hold up the rest"
        );
        Assert(
            KeptView.ReportsAdd(),
            "the line about a change of the node counts each grid once, with its longest times"
        );
        long ticked = 0;
        Assert(
            KeptView.StoodStill(ref ticked, 5000) == 0
                && KeptView.StoodStill(ref ticked, 5016) == 0
                && KeptView.StoodStill(ref ticked, 35_016) == 30_000
                && KeptView.StoodStill(ref ticked, 35_032) == 0,
            "a long frame is off no deadline"
        );
        Assert(GhostGrids.LooseSurvivesTheWire(), "loose entities survive the end marker");
        Assert(
            read.Grids.Count == 1
                && read.Grids[0].Sum == had.Sum
                && read.Grids[0].Blocks.SequenceEqual(had.Blocks)
                && !read.Grids[0].NamesLeftOut
                && read.Grids[0].Names.OrderBy(x => x.Value).SequenceEqual(had.Names),
            "the blocks and their names survive the codec"
        );

        // SE-3106: a block that was just hit gets its integrity from the next node, whatever the hash says.
        had.Unsure = [new Vector3I(-3, 0, 0)];
        read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(state));
        change.Clear();
        Assert(
            GridBlocks.Compare(read.Grids[0], had, remove, build, change)
                && change.SequenceEqual([new Vector3I(-3, 0, 0)]),
            "a block the client may have otherwise counts as changed"
        );
        LateIntegrity.Watch watch = new(100_000);
        Vector3I once = new(1, 0, 0),
            always = new(2, 0, 0);
        watch.Note(new Vector3I(9, 0, 0), 94_000);
        watch.Note(once, 96_000);
        List<string> sent = new();
        for (long at = 100_000; at <= 140_000; at += 500)
        {
            // Changes until long after the client came.
            if (at <= 125_000)
                watch.Note(always, at);
            foreach (Vector3I cell in watch.Take(at, 10))
                sent.Add($"{cell.X}@{(at - 100_000) / 1000.0}");
        }
        Assert(
            sent.SequenceEqual(["1@0", "2@10", "2@20", "2@28"]) && watch.Over(140_000),
            "once when it is quiet, every ten seconds while it isn't: " + string.Join(" ", sent)
        );
        watch = new(100_000);
        for (int i = 0; i < 25; i++)
            watch.Note(new Vector3I(i, 0, 0), 100_000);
        Assert(
            watch.Take(104_000, 10).Count == 10
                && watch.Take(104_100, 10).Count == 10
                && watch.Take(104_200, 10).Count == 5,
            "no more than asked for at a time"
        );

        // As much as a client may keep: the state is written, and only the largest grids go without their blocks.
        ClientHandoverState full = new();
        long most = ClientHandoverCodec.MaxKeptBytes;
        for (
            uint i = 1;
            ClientHandoverCodec.KeptBytes([new() { InventoryMessageIds = { 1 } }]) * i < most;
            i++
        )
            full.Replicables.Add(
                new ClientReplicableState
                {
                    NetworkId = i,
                    Key = i,
                    RootKey = i,
                    IsBody = true,
                    InventoryMessageIds = { i },
                }
            );
        foreach (int count in new[] { 150_000, 100, 90_000 })
        {
            GridBlocks one = new() { Grid = count };
            for (int i = 0; i < count; i++)
                one.Add(new Vector3I(i % 1000, i / 1000, 0), (uint)i);
            one.Unsure = count == 100 ? null : [new Vector3I(1, 0, 0)];
            full.Grids.Add(one);
        }
        read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(full));
        Assert(
            read.Replicables.Count == full.Replicables.Count
                && read.Grids.Select(one => one.Blocks?.Count).SequenceEqual([null, 100, 90_000])
                && read.Grids[0].Sum == full.Grids[0].Sum,
            "a full state is written without the blocks of the largest grid"
        );
    }

    private static void GridPlaceWire()
    {
        GridPlace sent = new(
            72057594071482374,
            MatrixD.CreateWorld(
                new Vector3D(27.5, 1.3, -1e-7),
                Vector3D.Normalize(new Vector3D(1, 0, 2)),
                Vector3D.Up
            ),
            new Vector3(-1.5f, 0, 1e-9f)
        );
        static bool Same(MatrixD a, MatrixD b) =>
            Vector3D.Distance(a.Translation, b.Translation) < 1e-9
            && Vector3D.Distance(a.Forward, b.Forward) < 1e-9
            && Vector3D.Distance(a.Up, b.Up) < 1e-9;
        GridPlace read = GridPlace.Read("<x/>" + sent.Comment() + "<!--netids 1:2-->");
        Assert(
            read.Grid == sent.Grid && Same(read.Pose, sent.Pose) && read.Velocity == sent.Velocity,
            "a body's place on its grid survives the wire"
        );
        Assert(GridPlace.Read("<x/>") == null, "no place came along");
        Assert(!sent.TryNow(out _, out _), "no such grid here");
    }

    private static void InventoryMessageIds()
    {
        ClientHandoverState state = new ClientHandoverState();
        state.Replicables.Add(new ClientReplicableState { NetworkId = 11 });
        ClientReplicableState character = new ClientReplicableState { NetworkId = 12 };
        character.InventoryMessageIds.AddRange(new uint[] { 7, 0 });
        state.Replicables.Add(character);
        ClientHandoverState read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(state));
        Assert(
            read.Replicables[0].InventoryMessageIds.Count == 0
                && read.Replicables[1].InventoryMessageIds.SequenceEqual(new uint[] { 7, 0 }),
            "inventory counters survive the codec"
        );
        ClientHandoverState legacy = new ClientHandoverState();
        legacy.Replicables.Add(new ClientReplicableState { NetworkId = 12 });
        Assert(
            ClientHandoverCodec
                .Read(ClientHandoverCodec.Write(legacy))
                .Replicables.Single()
                .InventoryMessageIds.Count == 0,
            "a state without counters still reads"
        );

        var endpoint = new VRage.Network.Endpoint(
            new VRage.Network.EndpointId(76561198223054696UL),
            0
        );
        var source = new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup(
            new Sandbox.Game.MyInventory(),
            false,
            null
        );
        source.CreateClientData(endpoint);
        source.m_clientInventoryUpdate[endpoint].CurrentMessageId = 7;
        var exported = new List<uint>();
        ReplicationClientViewPatch.ExportInventoryMessageIds(
            new VRage.Network.IMyStateGroup[] { source },
            endpoint,
            exported
        );
        Assert(
            exported.SequenceEqual(new uint[] { 7 }),
            "the source's counter is exported: " + string.Join(",", exported)
        );
        var target = new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup(
            new Sandbox.Game.MyInventory(),
            false,
            null
        );
        target.CreateClientData(endpoint);
        Assert(
            target.m_clientInventoryUpdate[endpoint].CurrentMessageId == 0,
            "a fresh target counter starts at 0 (the defect)"
        );
        Assert(
            ReplicationClientViewPatch.ImportInventoryMessageIds(
                new VRage.Network.IMyStateGroup[] { target },
                endpoint,
                exported
            )
                && target.m_clientInventoryUpdate[endpoint].CurrentMessageId == 7,
            "the target continues from the source's counter"
        );
        Assert(
            !ReplicationClientViewPatch.ImportInventoryMessageIds(
                new VRage.Network.IMyStateGroup[] { target },
                endpoint,
                new List<uint> { 1, 2 }
            ),
            "groups that do not line up are left alone"
        );
        var untouched = new List<uint>();
        var fresh = new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup(
            new Sandbox.Game.MyInventory(),
            false,
            null
        );
        fresh.CreateClientData(endpoint);
        ReplicationClientViewPatch.ExportInventoryMessageIds(
            new VRage.Network.IMyStateGroup[] { fresh },
            endpoint,
            untouched
        );
        Assert(untouched.Count == 0, "an inventory that never sent a delta exports nothing");
    }

    /// <summary>
    /// SE-1554: what a client holds of an inventory whose changes had not all reached it travels with the client's
    /// view. The codec carries it (with and without the player mirror section, and still reads a state without
    /// it), only inventories with something undelivered are exported, the target then diffs against the client's
    /// items instead of its own, and sends the source's unacknowledged deltas again under their message ids.
    /// </summary>
    private static void InventoryHeldItems()
    {
        InventoryHeldItem iron = new InventoryHeldItem(
            3,
            100_000_000,
            0f,
            "MyObjectBuilder_Ore/Iron"
        );
        InventoryHeldItem bottle = new InventoryHeldItem(
            5,
            1_000_000,
            0.5f,
            "MyObjectBuilder_GasContainerObject/HydrogenBottle"
        );
        ClientHandoverState state = new ClientHandoverState();
        state.Replicables.Add(new ClientReplicableState { NetworkId = 20 });
        ClientReplicableState cargo = new ClientReplicableState { NetworkId = 21 };
        InventoryHeld second = new InventoryHeld { Group = 1, ItemsSaid = true };
        second.Items.Add(iron);
        second.Items.Add(bottle);
        second.Unsent.Add(new byte[] { 1, 2, 3 });
        second.Unsent.Add(Array.Empty<byte>());
        cargo.InventoryHeld.Add(second);
        cargo.InventoryHeld.Add(new InventoryHeld { Group = 2 });
        state.Replicables.Add(cargo);
        foreach (bool mirror in new[] { false, true })
        {
            state.MirrorHeld = mirror
                ? new List<MirrorHolding> { new MirrorHolding(76561198223054696UL, 0, true, false) }
                : null;
            ClientHandoverState read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(state));
            List<InventoryHeld> held = read.Replicables[1].InventoryHeld;
            Assert(
                read.Replicables[0].InventoryHeld.Count == 0
                    && held.Count == 2
                    && held[0].Group == 1
                    && held[0].ItemsSaid
                    && held[0].Items.SequenceEqual(new[] { iron, bottle })
                    && held[0].Unsent.Count == 2
                    && held[0].Unsent[0].SequenceEqual(new byte[] { 1, 2, 3 })
                    && held[0].Unsent[1].Length == 0
                    && held[1].Group == 2
                    && !held[1].ItemsSaid
                    && held[1].Items.Count == 0
                    && held[1].Unsent.Count == 0,
                "held inventory state survives the codec, mirror section " + mirror
            );
            Assert(
                mirror ? read.MirrorHeld?.Count == 1 : read.MirrorHeld == null,
                "the mirror section stays "
                    + (mirror ? "said" : "unsaid")
                    + " beside held inventory state"
            );
        }
        cargo.InventoryHeld.Clear();
        state.MirrorHeld = null;
        Assert(
            ClientHandoverCodec
                .Read(ClientHandoverCodec.Write(state))
                .Replicables.TrueForAll(x => x.InventoryHeld.Count == 0),
            "a state without held inventory state still reads"
        );

        VRage.Game.Entity.MyPhysicalInventoryItem Item(InventoryHeldItem row)
        {
            VRage.MyFixedPoint amount = default;
            amount.RawValue = row.AmountRaw;
            return new VRage.Game.Entity.MyPhysicalInventoryItem(
                amount,
                (VRage.Game.MyObjectBuilder_PhysicalObject)
                    VRage.ObjectBuilders.Private.MyObjectBuilderSerializerKeen.CreateNewObject(
                        VRage.Game.MyDefinitionId.Parse(row.Definition)
                    )
            )
            {
                ItemId = row.ItemId,
            };
        }
        VRage.MyFixedPoint seven = 7;
        var sent =
            new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup.InventoryDeltaInformation
            {
                HasChanges = true,
                MessageId = 4,
                ChangedItems = new Dictionary<uint, KeyValuePair<VRage.MyFixedPoint, float>>
                {
                    [3] = new KeyValuePair<VRage.MyFixedPoint, float>(seven, 0.25f),
                },
                RemovedItems = new List<uint> { 9, 8 },
                NewItems = new SortedDictionary<int, VRage.Game.Entity.MyPhysicalInventoryItem>
                {
                    [1] = Item(bottle),
                },
                SwappedItems = new Dictionary<uint, int> { [3] = 1 },
            };
        var wire = InventoryDeltaWire.Read(InventoryDeltaWire.Write(sent));
        Assert(
            wire.HasChanges
                && wire.MessageId == 4
                && wire.ChangedItems.Count == 1
                && wire.ChangedItems[3].Key == seven
                && wire.ChangedItems[3].Value == 0.25f
                && wire.RemovedItems.SequenceEqual(new uint[] { 9, 8 })
                && wire.NewItems.Count == 1
                && wire.NewItems[1].ItemId == bottle.ItemId
                && wire.NewItems[1].Amount.RawValue == bottle.AmountRaw
                && wire.NewItems[1].Content.SubtypeName == "HydrogenBottle"
                && wire.SwappedItems.Count == 1
                && wire.SwappedItems[3] == 1,
            "an inventory delta survives its byte form"
        );
        var empty = InventoryDeltaWire.Read(
            InventoryDeltaWire.Write(
                new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup.InventoryDeltaInformation
                {
                    MessageId = 6,
                }
            )
        );
        Assert(
            !empty.HasChanges
                && empty.MessageId == 6
                && empty.ChangedItems == null
                && empty.RemovedItems == null
                && empty.NewItems == null
                && empty.SwappedItems == null,
            "a delta without changes survives its byte form"
        );

        var endpoint = new VRage.Network.Endpoint(
            new VRage.Network.EndpointId(76561198223054696UL),
            0
        );
        Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup Group()
        {
            var group = new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup(
                new Sandbox.Game.MyInventory(),
                false,
                null
            );
            group.CreateClientData(endpoint);
            return group;
        }
        var clean = Group();
        var source = Group();
        var sourceData = source.m_clientInventoryUpdate[endpoint];
        sourceData.ClientItems.Add(
            new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup.ClientInvetoryData
            {
                Item = Item(iron),
                Amount = Item(iron).Amount,
            }
        );
        var groups = new VRage.Network.IMyStateGroup[] { clean, source };
        var exported = new List<InventoryHeld>();
        const int tight = 768 * 1024; // the part kept for inventories with a waiting change
        Assert(
            ReplicationClientViewPatch.ExportInventoryHeld(groups, endpoint, exported, tight) == 0
                && exported.Count == 0,
            "an inventory with nothing undelivered leaves the last of the budget to others"
        );
        Assert(
            ReplicationClientViewPatch.ExportInventoryHeld(groups, endpoint, exported) > 0
                && exported.Count == 2
                && exported[0].ItemsSaid
                && exported[0].Items.Count == 0
                && exported[1].ItemsSaid
                && exported[1].Items.SequenceEqual(new[] { iron }),
            "the client's items go along for inventories with nothing undelivered too"
        );
        var same = Group();
        same.m_clientInventoryUpdate[endpoint].ClientItems.Add(sourceData.ClientItems[0]);
        var older = Group();
        var told = new List<VRage.Network.IMyStateGroup>();
        ReplicationClientViewPatch.ImportInventoryHeld(
            new VRage.Network.IMyStateGroup[] { Group(), same },
            endpoint,
            exported,
            told.Add
        );
        Assert(
            told.Count == 0 && !same.m_clientInventoryUpdate[endpoint].Dirty,
            "a target that knows the client's items compares nothing again"
        );
        ReplicationClientViewPatch.ImportInventoryHeld(
            new VRage.Network.IMyStateGroup[] { Group(), older },
            endpoint,
            exported,
            told.Add
        );
        Assert(
            told.SequenceEqual(new[] { older })
                && older.m_clientInventoryUpdate[endpoint].Dirty
                && older.m_clientInventoryUpdate[endpoint].ClientItems.Count == 1,
            "a target with an older copy takes over what the client has"
        );
        exported.Clear();
        Assert(
            ReplicationClientViewPatch.ExportInventoryHeld(
                groups,
                endpoint,
                exported,
                tight,
                replaced: true
            ) > 0
                && exported.Count == 2
                && exported[1].ItemsSaid
                && exported[1].Items.SequenceEqual(new[] { iron }),
            "the client's items go with an inventory another one takes the place of"
        );
        exported.Clear();
        sourceData.SendPackets[200] = sent;
        Assert(
            ReplicationClientViewPatch.ExportInventoryHeld(groups, endpoint, exported, tight) > 0
                && exported.Count == 1
                && exported[0].Group == 1
                && !exported[0].ItemsSaid
                && exported[0].Items.Count == 0
                && exported[0].Unsent.Count == 1,
            "an unacknowledged delta is exported when there is no room for the items"
        );
        exported.Clear();
        sourceData.Dirty = true;
        sourceData.FailedIncompletePackets.Add(
            new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup.InventoryDeltaInformation
            {
                MessageId = 2,
            }
        );
        Assert(
            ReplicationClientViewPatch.ExportInventoryHeld(groups, endpoint, exported, 0) == 0
                && exported.Count == 0,
            "an inventory past the budget is not exported"
        );
        Assert(
            ReplicationClientViewPatch.ExportInventoryHeld(groups, endpoint, exported, tight) > 0
                && exported.Count == 1
                && exported[0].Group == 1
                && exported[0].ItemsSaid
                && exported[0].Items.SequenceEqual(new[] { iron })
                && exported[0].Unsent.Count == 2
                && InventoryDeltaWire.Read(exported[0].Unsent[0]).MessageId == 2
                && InventoryDeltaWire.Read(exported[0].Unsent[1]).MessageId == 4,
            "the source's record of the client's items and its undelivered deltas, by message id, are exported for the inventory with a waiting change"
        );

        var targetClean = Group();
        var target = Group();
        var targetData = target.m_clientInventoryUpdate[endpoint];
        Assert(
            targetData.ClientItems.Count == 0
                && !targetData.Dirty
                && targetData.FailedIncompletePackets.Count == 0,
            "a fresh target takes its own items for the client's (the defect)"
        );
        var marked = new List<VRage.Network.IMyStateGroup>();
        Assert(
            ReplicationClientViewPatch.ImportInventoryHeld(
                new VRage.Network.IMyStateGroup[] { targetClean },
                endpoint,
                exported,
                marked.Add
            ) == -1
                && marked.Count == 0,
            "groups that do not line up are left alone"
        );
        Assert(
            ReplicationClientViewPatch.ImportInventoryHeld(
                new VRage.Network.IMyStateGroup[] { targetClean, target },
                endpoint,
                exported,
                marked.Add
            ) == 1
                && marked.Count == 1
                && marked[0] == target
                && targetData.Dirty
                && !targetClean.m_clientInventoryUpdate[endpoint].Dirty,
            "the target's inventory is marked changed for the client"
        );
        Assert(
            targetData.FailedIncompletePackets.Count == 2
                && targetData.FailedIncompletePackets[0].MessageId == 2
                && targetData.FailedIncompletePackets[1].MessageId == 4
                && targetData.FailedIncompletePackets[1].NewItems.Count == 1
                && target.IsStillDirty(endpoint),
            "the target sends the source's undelivered deltas again under their ids"
        );
        Assert(
            targetData.ClientItems.Count == 1
                && targetData.ClientItems[0].Item.ItemId == iron.ItemId
                && targetData.ClientItems[0].Amount.RawValue == iron.AmountRaw
                && targetData.ClientItemsSorted.ContainsKey(iron.ItemId)
                && targetData.ClientItems[0].Item.Content.SubtypeName == "Iron",
            "the target holds the source's record of the client's items"
        );
        var delta = target.CalculateInventoryDiff(ref targetData);
        Assert(
            delta.HasChanges
                && delta.RemovedItems != null
                && delta.RemovedItems.SequenceEqual(new[] { iron.ItemId }),
            "the target's next delta carries the difference to the client's items"
        );

        // SE-2010: an inventory re-delivered by the target (the client had not acknowledged it) starts again at
        // message id 0 on both sides, so it takes the source's record of the client's items without its deltas.
        var redelivered = Group();
        var redeliveredData = redelivered.m_clientInventoryUpdate[endpoint];
        Assert(
            ReplicationClientViewPatch.ImportInventoryHeld(
                new VRage.Network.IMyStateGroup[] { Group(), redelivered },
                endpoint,
                exported,
                marked.Add,
                unsent: false
            ) == 1
                && redeliveredData.FailedIncompletePackets.Count == 0
                && redeliveredData.Dirty
                && redeliveredData.ClientItems.Count == 1
                && redeliveredData.ClientItems[0].Item.ItemId == iron.ItemId,
            "a re-delivered inventory takes the source's record of the client's items, not its deltas"
        );

        // SE-2052: an inventory taken out of the client's view without a destroy keeps the node's record for when it
        // comes back; a destroy sent to the client discards it.
        var kept = Group();
        var keptData = kept.m_clientInventoryUpdate[endpoint];
        keptData.CurrentMessageId = 7;
        keptData.ClientItems.Add(sourceData.ClientItems[0]);
        keptData.ClientItems.Add(sourceData.ClientItems[0]);
        keptData.ClientItemsSorted[iron.ItemId] = sourceData.ClientItems[0];
        keptData.SendPackets[200] = sent;
        InventoryViewKeep.Keep(kept, endpoint);
        kept.m_clientInventoryUpdate.Remove(endpoint);
        kept.CreateClientData(endpoint);
        var back = kept.m_clientInventoryUpdate[endpoint];
        Assert(
            InventoryViewKeep.Restore(kept, endpoint)
                && back.CurrentMessageId == 7
                && back.Dirty
                && back.ClientItems.Count == 1
                && back.ClientItems[0].Item.ItemId == iron.ItemId
                && back.FailedIncompletePackets.Count == 1,
            "an inventory added back to a client's view continues the kept message ids and record, one row per item"
        );
        Assert(!InventoryViewKeep.Restore(kept, endpoint), "a kept record is put back once");
        InventoryViewKeep.Keep(kept, endpoint);
        InventoryViewKeep.Forget(kept, endpoint.Id);
        kept.m_clientInventoryUpdate.Remove(endpoint);
        kept.CreateClientData(endpoint);
        Assert(
            !InventoryViewKeep.Restore(kept, endpoint)
                && kept.m_clientInventoryUpdate[endpoint].CurrentMessageId == 0,
            "after a destroy sent to the client the inventory starts again at message id 0"
        );

        // SE-3481: an inventory that comes later than its grid's data continues the record made with that.
        var late = new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup(
            new Sandbox.Game.MyInventory(),
            false,
            null
        );
        Assert(
            !InventoryViewKeep.Continue(late, endpoint),
            "without a record there is none to go on"
        );
        InventoryFirstRecordPatch.Prefix(late);
        late.RefreshClientData(endpoint);
        var lateData = late.m_clientInventoryUpdate[endpoint];
        lateData.ClientItems.Add(sourceData.ClientItems[0]);
        Assert(
            InventoryViewKeep.Continue(late, endpoint)
                && late.m_clientInventoryUpdate[endpoint] == lateData
                && lateData.Dirty
                && lateData.ClientItems.Count == 1,
            "a late inventory keeps the record of what came with the grid, and is compared with it"
        );

        // SE-3481: a message that is sent again goes whole under its number. Were it split, a client that has it already
        // would apply the rest twice, and one that hasn't would apply the rest after newer messages.
        var resent = Group();
        var resentData = resent.m_clientInventoryUpdate[endpoint];
        resentData.CurrentMessageId = 5;
        void Resend(
            Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup.InventoryDeltaInformation message,
            int used,
            int packetBits,
            Action<long> check
        )
        {
            using var stream = new VRage.Library.Collections.BitStream();
            stream.ResetWrite();
            for (int i = 0; i < used; i++)
                stream.WriteBool(true);
            resent.WriteDeltaWithSplit(resentData, ref message, stream, 5, packetBits);
            check(stream.BitPosition);
        }
        const int packetBits = 8 * 1200;
        Resend(
            sent, // its number is 4
            packetBits - 50,
            packetBits,
            end =>
                Assert(
                    end > packetBits
                        && resentData.SendPackets[5].MessageId == 4
                        && resentData.SendPackets[5].NewItems.Count == 1
                        && resentData.FailedIncompletePackets.Count == 0
                        && resentData.CurrentMessageId == 5,
                    "a message that doesn't fit goes past the packet's end whole, and the game takes it back"
                )
        );
        var large =
            new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup.InventoryDeltaInformation
            {
                MessageId = 4,
                HasChanges = true,
                RemovedItems = Enumerable.Range(0, 1000).Select(i => (uint)i).ToList(),
            };
        Resend(
            large,
            400,
            packetBits,
            end =>
                Assert(
                    end <= packetBits
                        && resentData.FailedIncompletePackets.Count == 1
                        && resentData.FailedIncompletePackets[0].MessageId == 5
                        && resentData.SendPackets[5].RemovedItems.Count
                            + resentData.FailedIncompletePackets[0].RemovedItems.Count
                            == 1000,
                    "one that is larger than a packet is split"
                )
        );
        Resend(
            resentData.SendPackets[5],
            packetBits / 8 - 1,
            packetBits,
            end =>
                Assert(
                    end <= packetBits && resentData.FailedIncompletePackets.Count == 1,
                    "and its part fits into an empty packet when it is sent again"
                )
        );
        // One item that is larger than what a packet of the node link has room for, as a datapad with a long text is.
        var pad =
            new Sandbox.Game.Replication.StateGroups.MyEntityInventoryStateGroup.InventoryDeltaInformation
            {
                MessageId = 7,
                HasChanges = true,
                NewItems = new SortedDictionary<int, VRage.Game.Entity.MyPhysicalInventoryItem>
                {
                    [0] = new(
                        1,
                        new Sandbox.Common.ObjectBuilders.Definitions.MyObjectBuilder_Datapad
                        {
                            SubtypeName = "Datapad",
                            Data = new string('x', 1000),
                        }
                    ),
                },
            };
        resentData.FailedIncompletePackets.Clear();
        uint number = resentData.CurrentMessageId;
        Resend(
            pad,
            400,
            8 * 1000,
            end =>
                Assert(
                    end > 8 * 1000
                        && resentData.SendPackets[5].NewItems.Count == 1
                        && resentData.FailedIncompletePackets.Count == 0
                        && resentData.CurrentMessageId == number,
                    "an item that is larger than a packet isn't replaced by an empty message"
                )
        );
    }

    /// T-0349/T-0350: which saves the write worker keeps retrying. An unbounded retry holds the save queue.
    private static void SaveRetryPolicyBounds()
    {
        Assert(
            SaveRetryPolicy.ShouldRetry("Periodic", 1)
                && !SaveRetryPolicy.ShouldRetry("Periodic", 2),
            "a Periodic save is retried once"
        );
        Assert(
            SaveRetryPolicy.ShouldRetry("HandoverTee", 2, unregistered: true)
                && !SaveRetryPolicy.ShouldRetry("HandoverTee", 3, unregistered: true),
            "a HandoverTee the registry could not be reached for is given up after three attempts"
        );
        Assert(
            SaveRetryPolicy.ShouldRetry("HandoverTee", 50, unregistered: false),
            "a HandoverTee that failed for another reason keeps retrying"
        );
        Assert(
            SaveRetryPolicy.ShouldRetry("Final", 50, unregistered: true),
            "a Final keeps retrying: nothing supersedes it"
        );
        Assert(
            SaveRetryPolicy.RegistryUnreachable(new System.Text.Json.JsonException("empty"))
                && SaveRetryPolicy.RegistryUnreachable(new System.IO.IOException("reset"))
                && !SaveRetryPolicy.RegistryUnreachable(
                    new System.Net.Http.HttpRequestException(
                        "conflict",
                        null,
                        System.Net.HttpStatusCode.Conflict
                    )
                ),
            "an empty answer or a transport error is unreachable; a 409 is a rejection"
        );
    }

    /// T-0350: what sets the registry hold from a thread other than the heartbeat, what a cached registry lookup does
    /// while it is set, the retry-line throttle, and the NetworkId generator not asking a registry that is away.
    /// <summary>
    /// T-0368: a modified asteroid the client holds is carried across a handover only when its copy is current and
    /// the target can address it; the codec carries what the target needs (and still reads a state without it).
    /// </summary>
    private static void VoxelCarryPolicyRules()
    {
        Assert(
            VoxelCarryPolicy.Source(planet: false, delivered: true, stale: false, unsettled: false)
                == VoxelCarry.Carry,
            "a delivered, current asteroid replica is exported (the defect: it was destroyed)"
        );
        Assert(
            VoxelCarryPolicy.Source(true, true, false, false) == VoxelCarry.Planet,
            "planets stay as they were"
        );
        Assert(
            VoxelCarryPolicy.Source(false, false, false, false) == VoxelCarry.NotDelivered,
            "a replica still streaming is not carried"
        );
        Assert(
            VoxelCarryPolicy.Source(false, true, true, false) == VoxelCarry.Stale,
            "a replica a journal write passed by is not carried"
        );
        Assert(
            VoxelCarryPolicy.Source(false, true, false, true) == VoxelCarry.Unsettled,
            "a source whose watermark overstates its storage does not carry"
        );

        VoxelCarry Target(
            bool present = true,
            bool groupsMatch = true,
            bool unsettled = false,
            bool ownEdits = false,
            long source = 7,
            long target = 7,
            bool sameIds = false,
            bool idsFree = true,
            bool viewed = false
        ) =>
            VoxelCarryPolicy.Target(
                present,
                groupsMatch,
                unsettled,
                ownEdits,
                source,
                target,
                sameIds,
                idsFree,
                viewed
            );
        Assert(
            Target() == VoxelCarry.Remap,
            "an unviewed target replicable takes the source's ids"
        );
        Assert(
            Target(sameIds: true, viewed: true, idsFree: false) == VoxelCarry.Carry,
            "ids that already agree carry, whoever else views it"
        );
        Assert(
            Target(target: 6) == VoxelCarry.Remap,
            "a target behind the source catches up from the journal"
        );
        Assert(
            Target(present: false) == VoxelCarry.Missing,
            "a voxel the target does not replicate falls back"
        );
        Assert(
            Target(groupsMatch: false) == VoxelCarry.Groups,
            "state groups that do not line up fall back"
        );
        Assert(
            Target(unsettled: true) == VoxelCarry.Unsettled,
            "a target replaying the storage falls back"
        );
        Assert(
            Target(ownEdits: true, sameIds: true) == VoxelCarry.OwnEdits,
            "a target edit the journal has not sequenced falls back"
        );
        Assert(
            Target(target: 8, sameIds: true) == VoxelCarry.Newer,
            "a target ahead of the client's copy falls back"
        );
        Assert(
            Target(viewed: true) == VoxelCarry.Viewed,
            "ids another client of the target knows are not changed"
        );
        Assert(
            Target(idsFree: false) == VoxelCarry.IdTaken,
            "an id held by another object is not taken"
        );
        Assert(
            VoxelCarryPolicy.Carries(VoxelCarry.Carry)
                && VoxelCarryPolicy.Carries(VoxelCarry.Remap)
                && Enum.GetValues(typeof(VoxelCarry))
                    .Cast<VoxelCarry>()
                    .Count(VoxelCarryPolicy.Carries) == 2,
            "every other verdict is a fallback"
        );
        Assert(
            VoxelCarryPolicy.Waits(VoxelCarry.Missing, 15, 0, expired: false),
            "a voxel the target has not generated yet is waited for (r42: destroyed ~1 s too early)"
        );
        Assert(
            VoxelCarryPolicy.Waits(VoxelCarry.Remap, 15, 3, expired: false)
                && !VoxelCarryPolicy.Waits(VoxelCarry.Remap, 15, 15, expired: false),
            "a target behind the client's copy is waited for, a caught-up one carries at once"
        );
        Assert(
            !VoxelCarryPolicy.Waits(VoxelCarry.Missing, 15, 0, expired: true)
                && !VoxelCarryPolicy.Waits(VoxelCarry.Newer, 15, 16, expired: false),
            "the wait ends at the deadline, and a target ahead falls back at once"
        );

        ClientHandoverState state = new ClientHandoverState();
        state.Replicables.Add(new ClientReplicableState { NetworkId = 11 });
        ClientReplicableState voxel = new ClientReplicableState
        {
            NetworkId = 12,
            VoxelEntityId = 488017231796082567,
            VoxelApplied = 7,
        };
        voxel.VoxelGroupIds.Add(13);
        state.Replicables.Add(voxel);
        ClientHandoverState read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(state));
        Assert(
            read.Replicables[0].VoxelEntityId == 0
                && read.Replicables[1].VoxelEntityId == 488017231796082567
                && read.Replicables[1].VoxelApplied == 7
                && read.Replicables[1].VoxelGroupIds.SequenceEqual(new uint[] { 13 })
                && read.Replicables[1].InventoryMessageIds.Count == 0,
            "a carried voxel survives the codec without inventory counters"
        );
        state.Replicables[0].InventoryMessageIds.Add(5);
        read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(state));
        Assert(
            read.Replicables[0].InventoryMessageIds.SequenceEqual(new uint[] { 5 })
                && read.Replicables[1].VoxelGroupIds.SequenceEqual(new uint[] { 13 }),
            "and beside them"
        );
        // SE-1192: the player mirror's delivered set rides after both, and on its own forces the empty sections before it.
        state.MirrorHeld = new List<MirrorHolding>
        {
            new(76561198223054696UL, 0, true, true),
            new(1234567890UL, 2, true, false),
            new(7UL, 0, false, true),
        };
        read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(state));
        Assert(
            read.MirrorHeld.SequenceEqual(state.MirrorHeld)
                && read.Replicables[1].VoxelGroupIds.SequenceEqual(new uint[] { 13 }),
            "the mirror's delivered set survives the codec beside a carried voxel"
        );
        ClientHandoverState mirrorOnly = new ClientHandoverState
        {
            MirrorHeld = new List<MirrorHolding>(),
        };
        mirrorOnly.Replicables.Add(new ClientReplicableState { NetworkId = 11 });
        read = ClientHandoverCodec.Read(ClientHandoverCodec.Write(mirrorOnly));
        Assert(
            read.MirrorHeld != null
                && read.MirrorHeld.Count == 0
                && read.Replicables.Single().VoxelEntityId == 0,
            "an empty delivered set is still a delivered set"
        );
        Assert(
            ClientHandoverCodec
                .Read(ClientHandoverCodec.Write(new ClientHandoverState()))
                .MirrorHeld == null,
            "a state without it reads as not said"
        );
    }

    /// <summary>T-0364: a storage generated after its entries were skipped, or regenerated, replays its journal.</summary>
    private static void VoxelReplayPolicyRules()
    {
        Assert(
            VoxelReplayPolicy.NeedsReplay(skipped: true, sameInstance: null),
            "a storage that appears after its entries were skipped replays"
        );
        Assert(
            VoxelReplayPolicy.NeedsReplay(skipped: false, sameInstance: false),
            "a regenerated storage (another voxel instance, same entity id) replays"
        );
        Assert(
            !VoxelReplayPolicy.NeedsReplay(skipped: false, sameInstance: true),
            "the instance the watermark was applied to does not replay"
        );
        Assert(
            !VoxelReplayPolicy.NeedsReplay(skipped: false, sameInstance: null),
            "a storage without a watermark has nothing to replay"
        );
        Assert(
            VoxelReplayPolicy.ReplayFrom(null) == 0 && VoxelReplayPolicy.ReplayFrom(12) == 12,
            "a replay starts at the catalogued base tail, else at the first entry"
        );
    }

    private static void RegistryHoldPolicyRules()
    {
        var refused = new System.Net.Http.HttpRequestException("connection refused");
        var unavailable = new System.Net.Http.HttpRequestException(
            "503",
            null,
            System.Net.HttpStatusCode.ServiceUnavailable
        );
        Assert(
            SaveRetryPolicy.RegistryNoAnswer(refused)
                && SaveRetryPolicy.RegistryNoAnswer(
                    new System.Threading.Tasks.TaskCanceledException("timeout")
                )
                && SaveRetryPolicy.RegistryNoAnswer(
                    new RegistryUnreachableException("registry unreachable", refused)
                ),
            "a refused connection or a timeout, wrapped by the save worker or not, is no answer"
        );
        Assert(
            !SaveRetryPolicy.RegistryNoAnswer(unavailable)
                && !SaveRetryPolicy.RegistryNoAnswer(new System.Text.Json.JsonException("empty"))
                && !SaveRetryPolicy.RegistryNoAnswer(
                    new RegistryUnreachableException("registry unreachable", unavailable)
                )
                && !SaveRetryPolicy.RegistryNoAnswer(
                    new InvalidOperationException("Registry unreachable: no node roster")
                ),
            "an answer, however bad, is left to the heartbeat; so is a site's own fail-fast exception"
        );

        Assert(
            RegistryHoldPolicy.CachedLookup(false, true, 100, 200)
                == RegistryHoldPolicy.Lookup.Cached
                && RegistryHoldPolicy.CachedLookup(false, true, 200, 200)
                    == RegistryHoldPolicy.Lookup.Fetch
                && RegistryHoldPolicy.CachedLookup(false, false, 0, 0)
                    == RegistryHoldPolicy.Lookup.Fetch,
            "with the registry reachable a lookup is cached until it expires and fetched after, as before"
        );
        Assert(
            RegistryHoldPolicy.CachedLookup(true, true, 100, 200)
                == RegistryHoldPolicy.Lookup.Cached
                && RegistryHoldPolicy.CachedLookup(true, true, 900000, 200)
                    == RegistryHoldPolicy.Lookup.Cached
                && RegistryHoldPolicy.CachedLookup(true, false, 0, 0)
                    == RegistryHoldPolicy.Lookup.Fail,
            "with the registry unreachable the last answer serves at any age, and none fails at once"
        );

        Assert(
            RegistryHoldPolicy.HeartbeatAnswering(10000, 9000)
                && !RegistryHoldPolicy.HeartbeatAnswering(10000, 8500),
            "a failure beside an answered heartbeat sets no hold; one 1.5 s after the last answer does"
        );

        long last = 0;
        Assert(
            RegistryHoldPolicy.LogDue(ref last, 1000, 10)
                && !RegistryHoldPolicy.LogDue(ref last, 1009, 10)
                && last == 1000
                && RegistryHoldPolicy.LogDue(ref last, 1010, 10)
                && last == 1010,
            "a throttled line is due first, and again one interval later"
        );

        // 75% of 1..64 is id 49. Unreachable: no attempt there, and running out throws without one.
        bool unreachable = true;
        long clock = 0;
        int calls = 0;
        bool fail = false;
        NetworkIdRangeGenerator generator = new NetworkIdRangeGenerator(
            new NetworkIdBlock(1, 64),
            () =>
            {
                calls++;
                return fail
                    ? throw new InvalidOperationException("registry unavailable")
                    : new NetworkIdBlock((uint)(100 * calls + 1), (uint)(100 * calls + 64));
            },
            () => unreachable,
            () => clock
        );
        for (int i = 0; i < 64; i++)
            generator.NextId();
        Assert(
            calls == 0,
            "an unreachable registry was asked for a prefetch " + calls + " time(s)"
        );
        bool threw = false;
        try
        {
            generator.NextId();
        }
        catch (System.Net.Http.HttpRequestException)
        {
            threw = true;
        }
        Assert(
            threw && calls == 0,
            "running out with the registry unreachable must throw at once: threw="
                + threw
                + " calls="
                + calls
        );
        unreachable = false;
        Assert(
            generator.NextId() == 101 && calls == 1,
            "the registry back, the same call allocates and issues the next block"
        );
        // A failed prefetch is retried after 5 s, not on every id past 75%.
        fail = true;
        calls = 0;
        for (int i = 0; i < 55; i++)
            generator.NextId();
        Assert(
            calls == 1,
            "a failed prefetch was retried inside its back-off: " + calls + " attempt(s)"
        );
        clock = 5000;
        fail = false;
        generator.NextId();
        Assert(
            calls == 2,
            "the prefetch must be retried once the back-off has passed: " + calls + " attempt(s)"
        );
    }

    /// T-0292: the fast classifier measures position over time with hysteresis and dwell - one
    /// teleport spike never enters, two consecutive fast samples do, and it leaves only after the
    /// exit dwell below the lower threshold.
    private static void FastMotionTrackerRules()
    {
        // Pinned at 1000 m/s (sync distance 3000): the steps below are absolute speeds.
        FastMotionTracker tracker = new FastMotionTracker(1000);
        List<(long, bool)> transitions = new List<(long, bool)>();
        tracker.Transition += (id, fast, speed) => transitions.Add((id, fast));
        double t = 0,
            x = 0;
        void Step(double speed)
        {
            t += 1;
            x += speed;
            tracker.Sample(
                new[]
                {
                    new KeyValuePair<long, VRageMath.Vector3D>(1, new VRageMath.Vector3D(x, 0, 0)),
                },
                t
            );
        }
        Step(0);
        Step(50000); // one teleport hop (admin move, respawn): a single spike
        Step(10);
        Assert(
            !tracker.IsFast(1) && transitions.Count == 0,
            "a single spike entered the fast state"
        );
        Step(1500);
        Assert(!tracker.IsFast(1), "one fast sample must not enter (dwell 2)");
        Step(10000);
        Assert(
            tracker.IsFast(1) && transitions.Count == 1 && transitions[0] == (1, true),
            "two fast samples must enter"
        );
        Assert(
            Math.Abs(tracker.SpeedOf(1) - 10000) < 1,
            "speed must be displacement over time, got " + tracker.SpeedOf(1)
        );
        Step(900); // between exit (800) and enter (1000): stays fast, resets nothing
        for (int i = 0; i < 4; i++)
            Step(100);
        Assert(tracker.IsFast(1), "left fast before the exit dwell (5 samples below 800)");
        Step(100);
        Assert(
            !tracker.IsFast(1) && transitions.Count == 2 && transitions[1] == (1, false),
            "must leave after 5 slow samples"
        );
        // Samples closer together than the minimum interval are ignored (no dt blow-up).
        tracker.Sample(
            new[]
            {
                new KeyValuePair<long, VRageMath.Vector3D>(
                    1,
                    new VRageMath.Vector3D(x + 5000, 0, 0)
                ),
            },
            t + 0.1
        );
        Assert(!tracker.IsFast(1) && tracker.SpeedOf(1) < 1000, "a sample 0.1 s later was used");
        // A member no longer present is forgotten.
        tracker.Sample(Array.Empty<KeyValuePair<long, VRageMath.Vector3D>>(), t + 2);
        Assert(tracker.SpeedOf(1) == 0, "a vanished member was kept");
        // A ship held at a 1000 m/s speed cap reads 1000 +- a little: it never enters (fast.enterMarginFraction),
        // and a reading clearly above the tolerance still does.
        FastMotionTracker capped = new FastMotionTracker(1000);
        double ct = 0,
            cx = 0;
        void Capped(double speed)
        {
            ct += 1;
            cx += speed;
            capped.Sample(
                new[]
                {
                    new KeyValuePair<long, VRageMath.Vector3D>(2, new VRageMath.Vector3D(cx, 0, 0)),
                },
                ct
            );
        }
        Capped(0);
        foreach (double reading in new[] { 1000.4, 1003, 999.7, 1006, 1002, 1009, 1001 })
            Capped(reading);
        Assert(
            !capped.IsFast(2),
            "a ship at a 1000 m/s cap entered the fast state (margin 1% = 10 m/s)"
        );
        Capped(1011);
        Capped(1012);
        Assert(capped.IsFast(2), "two readings above enterMps + margin must enter");
        // The hysteresis scales with the threshold: at 2000 m/s (sync distance 6000) 1500 never enters,
        // 2021 does (margin 20), and it leaves only below 1600.
        FastMotionTracker wide = new FastMotionTracker(2000);
        double wt = 0,
            wx = 0;
        void Wide(double speed)
        {
            wt += 1;
            wx += speed;
            wide.Sample(
                new[]
                {
                    new KeyValuePair<long, VRageMath.Vector3D>(3, new VRageMath.Vector3D(wx, 0, 0)),
                },
                wt
            );
        }
        Wide(0);
        foreach (double reading in new[] { 1500, 1500, 1500, 2015, 2018 })
            Wide(reading);
        Assert(
            !wide.IsFast(3),
            "at T=2000 a 1500 m/s member or one inside the 20 m/s margin entered"
        );
        Wide(2021);
        Wide(2030);
        Assert(wide.IsFast(3), "at T=2000 two readings above 2020 must enter");
        for (int i = 0; i < 5; i++)
            Wide(1700);
        Assert(wide.IsFast(3), "at T=2000 1700 m/s (above 0.8 T) must not leave");
        for (int i = 0; i < 5; i++)
            Wide(1500);
        Assert(!wide.IsFast(3), "at T=2000 five samples below 1600 must leave");
        // A member that arrives fast (handover) is fast from its first pass here and leaves only by the exit dwell;
        // the state rides the handover's per-entity map under the cluster's own key, next to plugin states.
        FastMotionTracker arrived = new FastMotionTracker(1000);
        arrived.Seed(4, new VRageMath.Vector3D(0, 0, 0), 100, 3000);
        Assert(arrived.IsFast(4) && arrived.SpeedOf(4) == 3000, "a seeded member is not fast");
        for (int i = 1; i <= 4; i++)
            arrived.Sample(
                new[]
                {
                    new KeyValuePair<long, VRageMath.Vector3D>(
                        4,
                        new VRageMath.Vector3D(i * 3000.0, 0, 0)
                    ),
                },
                100 + i
            );
        Assert(arrived.IsFast(4), "a seeded member still moving at 3000 m/s left the fast state");
        string carriedWire = PluginHandoverService.Leaving(
            new HashSet<long>(),
            new Dictionary<long, double> { [4] = 3000.5, [-9] = 1200 }
        );
        Dictionary<long, double> carried = PluginHandoverService.FastArrivals(carriedWire);
        Assert(
            carried.Count == 2 && carried[4] == 3000.5 && carried[-9] == 1200,
            "fast state lost in the handover map: " + string.Join(",", carried)
        );
        Assert(
            PluginHandoverService.FastArrivals(null).Count == 0
                && PluginHandoverService.Leaving(
                    new HashSet<long>(),
                    new Dictionary<long, double>()
                ) == null,
            "an empty fast map must add nothing to the network state"
        );
        // SE-1272: the sleeping grids ride the same map, beside a fast entry for the same id, and nothing else reads as asleep.
        string both = PluginHandoverService.Leaving(
            new HashSet<long>(),
            new Dictionary<long, double> { [4] = 3000.5 },
            new long[] { 4, 7 }
        );
        HashSet<long> asleep = PluginHandoverService.AsleepArrivals(both);
        Assert(
            asleep.SetEquals(new long[] { 4, 7 })
                && PluginHandoverService.FastArrivals(both)[4] == 3000.5,
            "asleep state lost in the handover map: " + string.Join(",", asleep)
        );
        Assert(
            PluginHandoverService.AsleepArrivals(null).Count == 0
                && PluginHandoverService.AsleepArrivals(carriedWire).Count == 0
                && PluginHandoverService.Leaving(new HashSet<long>(), null, new long[0]) == null,
            "no sleeping grid must add nothing and read as none"
        );
        // The derived threshold is the sync distance in use / 3 (this node's world).
        (double derived, string source) = FastMotionTracker.Threshold();
        double sync = MyLayers.GetSyncDistance();
        Assert(
            ClusterConfig.Get("fast.enterMps") != "auto"
                || sync <= 0
                || Math.Abs(derived - sync / 3.0) < 1e-6,
            "derived threshold "
                + derived
                + " ("
                + source
                + ") is not SyncDistance "
                + sync
                + " / 3"
        );
    }

    /// T-0309: a partition close closes a grid's non-block hierarchy children (a seated pilot) itself, but
    /// never a block or a subpart one by one - WeaponCore throws when a turret subpart closes under a live block.
    private static void CloseAttachedChildren()
    {
        Assert(
            PartitionPersistence.ClosesWithItsGrid(new VRage.Game.Entity.MyEntitySubpart()),
            "a subpart must be left to its grid"
        );
        Assert(
            PartitionPersistence.ClosesWithItsGrid(new Sandbox.Game.Entities.MyCubeBlock()),
            "a block must be left to its grid"
        );
        Assert(
            !PartitionPersistence.ClosesWithItsGrid(new VRage.Game.Entity.MyEntity()),
            "any other child (a seated pilot) is closed with the sweep"
        );
    }

    private static void SaveContainer()
    {
        byte[] body = Enumerable.Range(0, 4096).Select(value => (byte)(value * 31)).ToArray();
        BoundingSphereD sphere = new BoundingSphereD(new Vector3D(1, -2, 3), 4242);
        byte[] file = PartitionSaveFile.Write(
            0xABCDEF01,
            7,
            3,
            2,
            sphere,
            true,
            9,
            body,
            123456789
        );

        PartitionSaveFile.Parsed parsed = PartitionSaveFile.Read(file);
        Assert(parsed.PartitionId == 0xABCDEF01, "partition id did not survive the round trip");
        Assert(
            parsed.Generation == 7 && parsed.Sequence == 3 && parsed.Kind == 2,
            "envelope fields did not survive"
        );
        Assert(
            parsed.Anchored && parsed.EntityCount == 9 && parsed.ClusterTime == 123456789,
            "header fields did not survive"
        );
        Assert(
            parsed.Sphere.Center == sphere.Center
                && Math.Abs(parsed.Sphere.Radius - sphere.Radius) < 1e-9,
            "the sphere did not survive the round trip"
        );
        Assert(parsed.Body.SequenceEqual(body), "the body did not survive the round trip");

        // T-0147: the pooled-scratch writer must round-trip every compression branch - LZ4 (kind 1),
        // zstd (any other kind) and the stored-as-is fallback an incompressible body takes - on a
        // body larger than the 85 KB large-object threshold the change is about.
        Random random = new Random(147);
        byte[] noise = new byte[200_000];
        random.NextBytes(noise);
        byte[] periodic = Enumerable
            .Range(0, 200_000)
            .Select(value => (byte)(value * 31))
            .ToArray();
        foreach (
            (byte testKind, byte[] testBody, string label) in new[]
            {
                ((byte)1, periodic, "lz4"),
                ((byte)2, periodic, "zstd"),
                ((byte)1, noise, "lz4-incompressible"),
                ((byte)2, noise, "zstd-incompressible"),
            }
        )
        {
            byte[] written = PartitionSaveFile.Write(
                5,
                1,
                1,
                testKind,
                sphere,
                false,
                3,
                testBody,
                1
            );
            PartitionSaveFile.Parsed back = PartitionSaveFile.Read(written);
            Assert(
                back.Body.SequenceEqual(testBody),
                $"{label}: the body did not survive the round trip"
            );
            Assert(
                back.Kind == testKind && back.EntityCount == 3,
                $"{label}: envelope fields did not survive"
            );
            Assert(
                label.EndsWith("incompressible")
                    ? written.Length > testBody.Length
                    : written.Length < testBody.Length / 4,
                $"{label}: unexpected stored size {written.Length} for a {testBody.Length} byte body"
            );
            // ReadHeader: same envelope and checksum, no body; still rejects a corrupted stored body.
            // The trailer checksum is over the STORED bytes, so it equals BodyChecksum(body) only
            // where the body is stored as-is (the incompressible fallback) - the 2026-09-15 w32
            // self-test failure was this assertion asked of the compressed branches.
            PartitionSaveFile.Parsed head = PartitionSaveFile.ReadHeader(written);
            Assert(
                head.Body == null
                    && head.BodyChecksum == back.BodyChecksum
                    && head.Kind == testKind
                    && head.EntityCount == 3,
                $"{label}: ReadHeader disagrees with Read"
            );
            Assert(
                label.EndsWith("incompressible")
                    == (head.BodyChecksum == PartitionSaveFile.BodyChecksum(testBody)),
                $"{label}: the trailer checksum must cover the stored bytes (equal to the body's only when stored as-is)"
            );
            byte[] damaged = (byte[])written.Clone();
            damaged[written.Length / 2] ^= 0xFF;
            AssertThrows(
                () => PartitionSaveFile.ReadHeader(damaged),
                $"{label}: ReadHeader accepted a corrupted body"
            );
        }

        PartitionSaveFile.ValidateEnvelope(parsed, 0xABCDEF01, 7, 3);
        AssertThrows(
            () => PartitionSaveFile.ValidateEnvelope(parsed, 0xABCDEF02, 7, 3),
            "a wrong partition id was accepted"
        );
        AssertThrows(
            () => PartitionSaveFile.ValidateEnvelope(parsed, 0xABCDEF01, 8, 3),
            "a wrong generation was accepted"
        );
        AssertThrows(
            () => PartitionSaveFile.ValidateEnvelope(parsed, 0xABCDEF01, 7, 4),
            "a wrong sequence was accepted"
        );

        byte[] flipped = (byte[])file.Clone();
        flipped[^1] ^= 0xFF;
        AssertThrows(() => PartitionSaveFile.Read(flipped), "a corrupted body was accepted");

        byte[] header = (byte[])file.Clone();
        header[0] ^= 0xFF;
        AssertThrows(() => PartitionSaveFile.Read(header), "a corrupted magic/header was accepted");

        AssertThrows(
            () => PartitionSaveFile.Read(file.Take(file.Length / 2).ToArray()),
            "a truncated file was accepted"
        );
        AssertThrows(
            () => PartitionSaveFile.Read(Array.Empty<byte>()),
            "an empty file was accepted"
        );

        // An empty body is legal and must still round-trip.
        PartitionSaveFile.Parsed empty = PartitionSaveFile.Read(
            PartitionSaveFile.Write(
                1,
                1,
                1,
                0,
                new BoundingSphereD(Vector3D.Zero, 1),
                false,
                0,
                Array.Empty<byte>(),
                0
            )
        );
        Assert(
            empty.EntityCount == 0 && empty.Body.Length == 0,
            "an empty body did not round-trip"
        );
    }

    /// P3-SUN-01's pure half (WorldAuthority.md §8.2): delta semantics never rebase and never move
    /// the clock backward, the same value is a zero delta (no loopback), and the persisted
    /// SunTimeOffset + last slider value survive the global-save section round trip.
    private static void TimeOfDay()
    {
        const double period = 120;
        Assert(
            TimeOfDayService.DeltaMilliseconds(0, 30, period) == 30 * 60000L,
            "a forward set is a plain delta"
        );
        Assert(
            TimeOfDayService.DeltaMilliseconds(30, 30, period) == 0,
            "the same value must be a zero delta (no loopback)"
        );
        // Backward by 30 minutes on a 120-minute sun: served 90 minutes forward - same angle, monotonic clock.
        Assert(
            TimeOfDayService.DeltaMilliseconds(60, 30, period) == 90 * 60000L,
            "a backward set is served forward"
        );
        // Backward by exactly one rotation lands on a zero delta.
        Assert(
            TimeOfDayService.DeltaMilliseconds(120, 0, period) == 0,
            "a whole-rotation step back is a no-op"
        );
        Assert(
            TimeOfDayService.DeltaMilliseconds(0, 30, period) >= 0
                && TimeOfDayService.DeltaMilliseconds(119, 1, period) == 2 * 60000L,
            "delta wraps by whole rotations"
        );

        string record = System.Text.Json.JsonSerializer.Serialize(
            new TimeOfDayService.TimeOfDaySnapshot(42.5f, 3_600_000)
        );
        var parsed =
            System.Text.Json.JsonSerializer.Deserialize<TimeOfDayService.TimeOfDaySnapshot>(record);
        Assert(
            parsed.TimeOfDay == 42.5f && parsed.OffsetMilliseconds == 3_600_000,
            "the persisted record round-trips"
        );
    }

    // -- assertions --------------------------------------------------------

    /// <summary>
    /// T-0153: the round-trip gate's per-node normalisations, pinned against the XML shape of the
    /// handover-diff dumps they came from. A frame stamp differing across nodes is no residual;
    /// the state next to it still is.
    /// </summary>
    /// T-0263: a disposed HkWorld forgets its released batch buffers, and a batch call on it writes nothing
    /// (the vanilla path wrote the body pointer into the freed buffer: two node SIGSEGVs).
    private static void HavokDisposedWorld()
    {
        // Havok allocates through a per-thread memory router that only the game and physics threads have:
        // the control server's HTTP thread crashed in HkWorld's constructor (bench 2026-09-29 12:32).
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    HavokDisposedWorldOnGameThread();
                }
                catch (Exception error)
                {
                    failure = error;
                }
                finally
                {
                    done.Set();
                }
            },
            "self-test havok-disposed-world"
        );
        Assert(
            done.Wait(TimeSpan.FromSeconds(30)),
            "the game thread did not run the section within 30 s"
        );
        if (failure != null)
            throw failure;
    }

    private static void HavokDisposedWorldOnGameThread()
    {
        Havok.HkWorld world = new Havok.HkWorld(false, 100f, 1f, false, 4);
        (IntPtr add, IntPtr remove) = HavokDisposedWorldGuard.BatchPointers(world);
        Assert(
            add != IntPtr.Zero && remove != IntPtr.Zero,
            "a new world has no batch buffers (the fixture is wrong)"
        );
        world.Dispose();
        (add, remove) = HavokDisposedWorldGuard.BatchPointers(world);
        Assert(
            add == IntPtr.Zero && remove == IntPtr.Zero,
            "a disposed world kept its released batch buffers: add=0x"
                + add.ToString("x")
                + " remove=0x"
                + remove.ToString("x")
        );
        long before = HavokDisposedWorldGuard.Skipped;
        world.RemoveRigidBodyBatch(null);
        world.AddRigidBodyBatch(null);
        world.FinishBatch();
        (add, remove) = HavokDisposedWorldGuard.BatchPointers(world);
        Assert(
            HavokDisposedWorldGuard.Skipped == before + 2
                && add == IntPtr.Zero
                && remove == IntPtr.Zero,
            "batch calls on a disposed world were not skipped (skipped "
                + (HavokDisposedWorldGuard.Skipped - before)
                + ")"
        );
    }

    private static void InventoryRoundTrip()
    {
        static string Item(string subtype, string amount, string type = "Ore") =>
            $"""
                <MyObjectBuilder_InventoryItem>
                  <Amount>{amount}</Amount>
                  <PhysicalContent xsi:type="MyObjectBuilder_{type}"><SubtypeName>{subtype}</SubtypeName></PhysicalContent>
                </MyObjectBuilder_InventoryItem>
                """;

        static string Inventory(string items) =>
            $"""
                <Inventory xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><Items>{items}</Items></Inventory>
                """;

        string iron = Item("Iron", "25");
        string drill = Item("HandDrillItem", "0", "PhysicalGunObject");
        string welder = Item("WelderItem", "1", "PhysicalGunObject");
        (string Left, string Right, bool Equal)[] cases =
        [
            (drill + iron + Item("Nickel", "0.009999") + welder, iron + welder, true),
            ("", Item("Stone", "0.009999"), true),
            ("", Item("Stone", "0.01"), false),
            (Item("Iron", "0.009"), Item("Iron", "0.011"), true),
            (Item("Iron", "0.009"), Item("Nickel", "0.011"), false),
            (Item("Iron", "0.009"), Item("Iron", "0.019"), false),
            (iron, Item("Iron", "25.009999"), true),
            (iron, Item("Iron", "25.01"), false),
            (Item("Iron", "10000000"), Item("Iron", "10000000.02"), false),
            (Item("Iron", "25", "Ingot"), Item("Iron", "25.009", "Ingot"), false),
            (Item("Iron", "1", "Ingot"), Item("Iron", "1.000024", "Ingot"), true),
            (Item("Iron", "0.009") + Item("Iron", "0.015"), Item("Iron", "0.015"), true),
            (
                Item("Iron", "0.009") + Item("Iron", "0.015"),
                Item("Iron", "0.011") + Item("Iron", "0.024"),
                true
            ),
            (iron + welder, welder + iron, false),
            (welder, "", false),
        ];
        foreach ((string left, string right, bool equal) in cases)
        {
            List<string> residuals = ImportRoundTrip.ResidualsOfXml(
                Inventory(left),
                Inventory(right)
            );
            Assert(
                (residuals.Count == 0) == equal,
                $"Inventory comparison expected equal={equal} for {left} vs {right}: {string.Join("; ", residuals)}"
            );
        }
    }

    private static void RoundTripNormalize()
    {
        // T-0363: the capture writes the capacity Init restores; a value inside the range is never touched.
        Assert(
            ImportRoundTrip.ClampCapacity(100000.27f, 100000f) == 100000f
                && ImportRoundTrip.ClampCapacity(-1f, 100000f) == 0f,
            "an overfull or negative fuel capacity must be captured as Init restores it"
        );
        Assert(
            ImportRoundTrip.ClampCapacity(4000f, 100000f) == 4000f
                && ImportRoundTrip.ClampCapacity(5f, float.PositiveInfinity) == 5f,
            "a capacity inside its range, or of a block without a maximum, must be captured unchanged"
        );
        const string shape =
            "<MyObjectBuilder_Sector xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><SectorObjects>"
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_OffensiveCombatBlock\"><EntityId>2</EntityId>"
            + "<ComponentContainer><Components><ComponentData><TypeId>MyOffensiveCombatComponent</TypeId>"
            + "<Component xsi:type=\"MyObjectBuilder_OffensiveCombatHitAndRun\"><RetreatTimeout>30</RetreatTimeout>"
            + "<HitAndRunState><CurrentState>{0}</CurrentState><RunAwayDirection><X>0</X><Y>0</Y><Z>0</Z></RunAwayDirection>"
            + "<LastPosition xsi:nil=\"true\" /><RunAwayStartedFrame>{1}</RunAwayStartedFrame></HitAndRunState>"
            + "</Component></ComponentData></Components></ComponentContainer></MyObjectBuilder_CubeBlock>"
            + "</CubeBlocks></MyObjectBuilder_EntityBase></SectorObjects></MyObjectBuilder_Sector>";
        string source = string.Format(shape, "None", "-8420675"),
            target = string.Format(shape, "None", "-8436099");
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(source, target);
        Assert(
            residuals.Count == 0,
            "RunAwayStartedFrame (a per-node frame stamp) was reported as a residual: "
                + string.Join("; ", residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            source,
            string.Format(shape, "RunningAway", "-8436099")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("HitAndRunState/CurrentState"),
            "the hit-and-run STATE must stay validated, got: " + string.Join("; ", residuals)
        );
        // The rule is scoped to HitAndRunState: a same-named element elsewhere is still compared.
        residuals = ImportRoundTrip.ResidualsOfXml(
            "<A><RunAwayStartedFrame>1</RunAwayStartedFrame></A>",
            "<A><RunAwayStartedFrame>2</RunAwayStartedFrame></A>"
        );
        Assert(
            residuals.Count == 1,
            "RunAwayStartedFrame outside HitAndRunState was normalised away"
        );
        // SE1-0114: a safe zone block's countdowns are relative to each node's game clock; the import
        // drift (117 ms on the bench) is tolerated, a reset countdown is not.
        const string zone =
            "<MyObjectBuilder_Sector xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><SectorObjects>"
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_SafeZoneBlock\"><EntityId>2</EntityId>"
            + "<ComponentContainer><Components><ComponentData><TypeId>MySafeZoneComponent</TypeId>"
            + "<Component xsi:type=\"MyObjectBuilder_SafeZoneComponent\"><UpkeepTime>{0}</UpkeepTime>"
            + "<Activating>false</Activating><ActivationTime>{0}</ActivationTime>"
            + "</Component></ComponentData></Components></ComponentContainer></MyObjectBuilder_CubeBlock>"
            + "</CubeBlocks></MyObjectBuilder_EntityBase></SectorObjects></MyObjectBuilder_Sector>";
        residuals = ImportRoundTrip.ResidualsOfXml(
            string.Format(zone, "-32922997"),
            string.Format(zone, "-32923114")
        );
        Assert(
            residuals.Count == 0,
            "a safe zone countdown 117 ms apart was reported as a residual: "
                + string.Join("; ", residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            string.Format(zone, "3600000"),
            string.Format(zone, "0")
        );
        Assert(
            residuals.Count == 2,
            "a reset safe zone countdown must stay a residual, got: " + string.Join("; ", residuals)
        );
        // T-0290: mod storage keyed by the base type on the source, by its own type after the import
        // (handover-diff 215809, w33 2026-09-29). The key is one spelling; the stored data stays validated.
        const string storage =
            "<MyObjectBuilder_Sector xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><SectorObjects>"
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><ComponentContainer><Components>"
            + "<ComponentData><TypeId>{0}</TypeId><Component xsi:type=\"MyObjectBuilder_ModStorageComponent\"><Storage><dictionary><item>"
            + "<Key>29ffd684-13d7-4045-bf76-cd48bf80e36a</Key><Value>{1}</Value></item></dictionary></Storage></Component></ComponentData>"
            + "</Components></ComponentContainer></MyObjectBuilder_EntityBase></SectorObjects></MyObjectBuilder_Sector>";
        residuals = ImportRoundTrip.ResidualsOfXml(
            string.Format(storage, "MyModStorageComponentBase", "CAAQ"),
            string.Format(storage, "MyModStorageComponent", "CAAQ")
        );
        Assert(
            residuals.Count == 0,
            "the mod storage component's key (base vs own type) was reported: "
                + string.Join("; ", residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            string.Format(storage, "MyModStorageComponentBase", "CAAQ"),
            string.Format(storage, "MyModStorageComponent", "CAAR")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("Storage"),
            "the mod storage DATA must stay validated, got: " + string.Join("; ", residuals)
        );
        RoundTripNormalizePilotedSmallGrid();
        RoundTripNormalizeProjectedGrids();
        RoundTripNormalizeLoadDerivedLeftovers();
    }

    /// <summary>
    /// #1253 (octahedron-1191, 2026-10-20): the residual classes left after #1216 and #1245 - a loaded meteor's
    /// basis carries its Init scale, a seated pilot's breath saws the seat's oxygen level, MES stamps its NPC record
    /// with the writing node's clock, and a zero-amount stockpile item vanishes on load. Each is checked with a
    /// control that must still fail.
    /// </summary>
    private static void RoundTripNormalizeLoadDerivedLeftovers()
    {
        const string head =
            "<MyObjectBuilder_Sector xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><SectorObjects>";
        const string tail = "</SectorObjects></MyObjectBuilder_Sector>";
        string Report(List<string> found) => string.Join("; ", found);

        // A meteor's Forward/Up are as long as its Init scale; the direction stays compared.
        string Body(string type, string forward, string up) =>
            head
            + "<MyObjectBuilder_EntityBase xsi:type=\""
            + type
            + "\"><EntityId>1</EntityId>"
            + "<PositionAndOrientation><Position x=\"1\" y=\"2\" z=\"3\" /><Forward "
            + forward
            + " /><Up "
            + up
            + " />"
            + "<Orientation><X>0</X><Y>0</Y><Z>0</Z><W>1</W></Orientation></PositionAndOrientation></MyObjectBuilder_EntityBase>"
            + tail;
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(
            Body("MyObjectBuilder_Meteor", "x=\"0\" y=\"0\" z=\"-1\"", "x=\"0\" y=\"1\" z=\"0\""),
            Body(
                "MyObjectBuilder_Meteor",
                "x=\"0\" y=\"0\" z=\"-1.3051158\"",
                "x=\"0\" y=\"1.3051158\" z=\"0\""
            )
        );
        Assert(
            residuals.Count == 0,
            "a loaded meteor's scaled basis was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Body("MyObjectBuilder_Meteor", "x=\"0\" y=\"0\" z=\"-1\"", "x=\"0\" y=\"1\" z=\"0\""),
            Body("MyObjectBuilder_Meteor", "x=\"1.3\" y=\"0\" z=\"0\"", "x=\"0\" y=\"1.3\" z=\"0\"")
        );
        Assert(
            residuals.Count == 2 && residuals.TrueForAll(entry => entry.Contains("/Forward/")),
            "a meteor's DIRECTION must stay validated, got: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Body("MyObjectBuilder_CubeGrid", "x=\"0\" y=\"0\" z=\"-1\"", "x=\"0\" y=\"1\" z=\"0\""),
            Body(
                "MyObjectBuilder_CubeGrid",
                "x=\"0\" y=\"0\" z=\"-1.3\"",
                "x=\"0\" y=\"1.3\" z=\"0\""
            )
        );
        Assert(
            residuals.Count == 2,
            "a GRID's basis length must stay validated, got: " + Report(residuals)
        );

        // A seat's fill level within a breath or two; the seated pilot's reading of it is derived.
        string Seat(string level, string pilotLevel, string freeLevel) =>
            head
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Cockpit\"><SubtypeName>SmallBlockCockpit</SubtypeName><EntityId>2</EntityId>"
            + "<Pilot><EntityId>9</EntityId><EnvironmentOxygenLevel>"
            + pilotLevel
            + "</EnvironmentOxygenLevel></Pilot>"
            + "<OxygenLevel>"
            + level
            + "</OxygenLevel></MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_Character\"><EntityId>8</EntityId><EnvironmentOxygenLevel>"
            + freeLevel
            + "</EnvironmentOxygenLevel></MyObjectBuilder_EntityBase>"
            + tail;
        residuals = ImportRoundTrip.ResidualsOfXml(
            Seat("1", "1", "1"),
            Seat("0.99895", "0.99895", "1")
        );
        Assert(
            residuals.Count == 0,
            "a seat's one-breath oxygen step was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Seat("1", "1", "1"), Seat("0.5", "0.5", "1"));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/OxygenLevel"),
            "a seat's LOST oxygen must stay validated, got: " + Report(residuals)
        );
        // SE-1154: a free character's reading is re-derived from its surroundings as well (handover-drift checks its suit).
        residuals = ImportRoundTrip.ResidualsOfXml(Seat("1", "1", "1"), Seat("1", "1", "0"));
        Assert(
            residuals.Count == 0,
            "a FREE character's reading of the air around it was reported: " + Report(residuals)
        );

        // MES's NpcData: only the LastChangeToData stamp (field 25) leaves the comparison.
        string Record(string name, byte stamp) =>
            Convert.ToBase64String(
                new byte[] { 0x22, 0x01, (byte)name[0], 0xCA, 0x01, 0x04, 0x08, stamp, 0x10, 0x05 }
            );
        string Storage(string key, string value) =>
            head
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><ComponentContainer><Components>"
            + "<ComponentData><TypeId>MyModStorageComponent</TypeId><Component xsi:type=\"MyObjectBuilder_ModStorageComponent\"><Storage><dictionary><item>"
            + "<Key>"
            + key
            + "</Key><Value>"
            + value
            + "</Value></item></dictionary></Storage></Component></ComponentData>"
            + "</Components></ComponentContainer></MyObjectBuilder_EntityBase>"
            + tail;
        const string npcData = "29ffd684-13d7-4045-bf76-cd48bf80e36a";
        residuals = ImportRoundTrip.ResidualsOfXml(
            Storage(npcData, Record("A", 2)),
            Storage(npcData, Record("A", 4))
        );
        Assert(
            residuals.Count == 0,
            "MES's LastChangeToData stamp was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Storage(npcData, Record("A", 2)),
            Storage(npcData, Record("B", 2))
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("Storage"),
            "the rest of MES's NPC record must stay validated, got: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Storage("ad4dbd09-359d-48f5-9f48-54d352b59171", Record("A", 2)),
            Storage("ad4dbd09-359d-48f5-9f48-54d352b59171", Record("A", 4))
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("Storage"),
            "another storage key's data must stay validated byte for byte, got: "
                + Report(residuals)
        );

        // A zero-amount stockpile item does not survive a load; a real stockpile does.
        string Item(string subtype, string amount) =>
            "<Items xsi:type=\"MyObjectBuilder_StockpileItem\"><SubtypeName /><Amount>"
            + amount
            + "</Amount><PhysicalContent xsi:type=\"MyObjectBuilder_Component\"><SubtypeName>"
            + subtype
            + "</SubtypeName></PhysicalContent></Items>";
        string Block(string stockpile) =>
            head
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_CameraBlock\"><SubtypeName>SmallCameraBlock</SubtypeName><EntityId>2</EntityId>"
            + (
                stockpile == null
                    ? ""
                    : "<ConstructionStockpile><SubtypeName />"
                        + stockpile
                        + "</ConstructionStockpile>"
            )
            + "<CustomName>Camera 2</CustomName></MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + tail;
        residuals = ImportRoundTrip.ResidualsOfXml(Block(Item("Scrap", "0")), Block(null));
        Assert(
            residuals.Count == 0,
            "an empty construction stockpile item was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Block(Item("Scrap", "0") + Item("SteelPlate", "3")),
            Block(Item("SteelPlate", "3"))
        );
        Assert(
            residuals.Count == 0,
            "a zero-amount item next to a real one was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Block(Item("SteelPlate", "3")), Block(null));
        Assert(
            residuals.Exists(entry => entry.Contains("ConstructionStockpile")),
            "a stockpile holding components must stay validated, got: " + Report(residuals)
        );

        // #1382: a block whose skin has a DefaultColor takes the skin's colour at its next UpdateVisual.
        string Painted(string skin, string hsv) =>
            head
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Door\"><SubtypeName>SmallDoor</SubtypeName><EntityId>2</EntityId><Min x=\"0\" y=\"0\" z=\"0\" />"
            + "<ColorMaskHSV "
            + hsv
            + " />"
            + (skin == null ? "" : "<SkinSubtypeId>" + skin + "</SkinSubtypeId>")
            + "</MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + tail;
        const string spawned = "x=\"0.275\" y=\"-0.8\" z=\"-0.45\"",
            golden = "x=\"0.14583334\" y=\"0.69411767\" z=\"-0.33333334\"";
        residuals = ImportRoundTrip.ResidualsOfXml(
            Painted("Golden_Armor", spawned),
            Painted("Golden_Armor", golden)
        );
        Assert(
            residuals.Count == 0,
            "a Golden_Armor block taking its skin's default colour was reported: "
                + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Painted("Silver_Armor", spawned),
            Painted("Silver_Armor", "x=\"0.2777778\" y=\"-0.95588237\" z=\"0.06666672\"")
        );
        Assert(
            residuals.Count == 0,
            "a Silver_Armor block taking its skin's default colour was reported: "
                + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Painted(null, spawned), Painted(null, golden));
        Assert(
            residuals.Count == 3 && residuals.TrueForAll(entry => entry.Contains("ColorMaskHSV")),
            "an unskinned block's colour must stay validated, got: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Painted("Rusty_Armor", spawned),
            Painted("Rusty_Armor", golden)
        );
        Assert(
            residuals.Count == 3 && residuals.TrueForAll(entry => entry.Contains("ColorMaskHSV")),
            "a block with a skin without a default colour must stay validated, got: "
                + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Painted("Golden_Armor", spawned),
            Painted("Rusty_Armor", spawned)
        );
        Assert(
            residuals.Exists(entry => entry.Contains("SkinSubtypeId")),
            "a lost skin must stay validated, got: " + Report(residuals)
        );
    }

    /// <summary>
    /// #1245 (octahedron-1191, 2026-10-20): the server projector remaps its blueprint to fresh entity ids
    /// whenever it re-registers, so an imported projector's ProjectedGrids came back as one grid missing and
    /// one extra on 194 partitions. The ids under a projection compare by position; what the blueprint
    /// holds, and which of its blocks each reference points at, stays compared.
    /// </summary>
    private static void RoundTripNormalizeProjectedGrids()
    {
        // Projector 72057594000000010 on real grid ...001 projects grid G with blocks B1 (a timer whose toolbar
        // slot names B2), B2 (a connector docked to an entity outside the blueprint) and B3; B1 and B3 form a
        // multiblock. The vanilla remap rewrites every one of those ids, the Names and the group id.
        string Projection(
            string g,
            string b1,
            string b2,
            string b3,
            string slot,
            string docked,
            string group,
            string subtype = "LargeBlockArmorBlock",
            bool third = true,
            string realGrid = "72057594000000001"
        ) =>
            "<MyObjectBuilder_Sector xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><SectorObjects>"
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>"
            + realGrid
            + "</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Projector\"><SubtypeName>LargeProjector</SubtypeName><EntityId>72057594000000010</EntityId>"
            + "<ProjectedGrids><MyObjectBuilder_CubeGrid><SubtypeName /><EntityId>"
            + g
            + "</EntityId><Name>"
            + g
            + "</Name><GridSizeEnum>Large</GridSizeEnum><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_TimerBlock\"><SubtypeName>TimerBlockLarge</SubtypeName><EntityId>"
            + b1
            + "</EntityId>"
            + "<MultiBlockId>"
            + group
            + "</MultiBlockId><Toolbar><Slots><Slot><Index>0</Index><Data xsi:type=\"MyObjectBuilder_ToolbarItemTerminalBlock\">"
            + "<BlockEntityId>"
            + slot
            + "</BlockEntityId><_Action>OnOff</_Action></Data></Slot></Slots></Toolbar></MyObjectBuilder_CubeBlock>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_ShipConnector\"><SubtypeName>Connector</SubtypeName><EntityId>"
            + b2
            + "</EntityId>"
            + "<Name>"
            + b2
            + "</Name><ConnectedEntityId>"
            + docked
            + "</ConnectedEntityId></MyObjectBuilder_CubeBlock>"
            + (
                third
                    ? "<MyObjectBuilder_CubeBlock><SubtypeName>"
                        + subtype
                        + "</SubtypeName><EntityId>"
                        + b3
                        + "</EntityId><MultiBlockId>"
                        + group
                        + "</MultiBlockId>"
                        + "<Min x=\"0\" y=\"0\" z=\"2\" /></MyObjectBuilder_CubeBlock>"
                    : ""
            )
            + "</CubeBlocks></MyObjectBuilder_CubeGrid></ProjectedGrids></MyObjectBuilder_CubeBlock>"
            + "</CubeBlocks></MyObjectBuilder_EntityBase></SectorObjects></MyObjectBuilder_Sector>";
        const string g = "72057594100000001",
            b1 = "72057594100000002",
            b2 = "72057594100000003",
            b3 = "72057594100000004";
        const string g2 = "72057594200000001",
            c1 = "72057594200000002",
            c2 = "72057594200000003",
            c3 = "72057594200000004";
        string source = Projection(g, b1, b2, b3, b2, "72057594100000099", "1849302");
        string Report(List<string> found) => string.Join("; ", found);

        List<string> residuals = ImportRoundTrip.ResidualsOfXml(
            source,
            Projection(g2, c1, c2, c3, c2, "72057594200000099", "40213")
        );
        Assert(
            residuals.Count == 0,
            "a projection remapped to new entity ids was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            source,
            Projection(g2, c1, c2, c3, c3, "72057594200000099", "40213")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("BlockEntityId"),
            "a toolbar slot that names ANOTHER block of the blueprint must stay validated, got: "
                + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            source,
            Projection(
                g2,
                c1,
                c2,
                c3,
                c2,
                "72057594200000099",
                "40213",
                subtype: "LargeHeavyBlockArmorBlock"
            )
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("SubtypeName"),
            "the blueprint's blocks must stay validated, got: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            source,
            Projection(g2, c1, c2, c3, c2, "72057594200000099", "40213", third: false)
        );
        Assert(
            residuals.Count > 0 && residuals.Any(entry => entry.Contains("ProjectedGrids")),
            "a block lost from the blueprint must stay validated, got: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            source,
            Projection(g2, c1, c2, c3, c2, "0", "40213")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("ConnectedEntityId"),
            "a docked blueprint connector that comes back undocked must stay validated, got: "
                + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            source,
            Projection(
                g,
                b1,
                b2,
                b3,
                b2,
                "72057594100000099",
                "1849302",
                realGrid: "72057594000000002"
            )
        );
        Assert(
            residuals.Count == 2 && residuals.All(entry => !entry.Contains("ProjectedGrids")),
            "the projector's own grid id must stay validated, got: " + Report(residuals)
        );
    }

    /// <summary>
    /// #1216 (octahedron-1191, 2026-10-20): a piloted Visitor Ion's raw dump pair differs in the cockpit
    /// LCD's animation stamp, the unconnected connectors' master flag and the seated pilot's pose, and the
    /// partitions it shared with NPC ships and Unknown Signal pods were HandoverBlocked by three classes the
    /// comparison did not yet know: a mod-rewritten autopilot speed limit, a slideshow's clock-derived
    /// slide and an Emotion Controller's output image. Each erase is checked with a control that must
    /// still fail.
    /// </summary>
    private static void RoundTripNormalizePilotedSmallGrid()
    {
        const string head =
            "<MyObjectBuilder_Sector xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><SectorObjects>";
        const string tail = "</SectorObjects></MyObjectBuilder_Sector>";
        string Pose(string x) =>
            "<PositionAndOrientation><Position x=\""
            + x
            + "\" y=\"20\" z=\"30\" /><Forward x=\"0\" y=\"0\" z=\"-1\" />"
            + "<Up x=\"0\" y=\"1\" z=\"0\" /><Orientation><X>0</X><Y>0</Y><Z>0</Z><W>1</W></Orientation></PositionAndOrientation>";
        string Character(string element, string attributes, string x) =>
            "<"
            + element
            + attributes
            + "><EntityId>9</EntityId>"
            + Pose(x)
            + "<CharacterModel>Default_Astronaut</CharacterModel><MovementState>Sitting</MovementState></"
            + element
            + ">";
        string Grid(string stamp, string master, string pilotX, string connected = "") =>
            "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\">"
            + "<EntityId>1</EntityId><GridSizeEnum>Small</GridSizeEnum><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Cockpit\"><SubtypeName>SmallBlockCockpit</SubtypeName><EntityId>2</EntityId>"
            + "<ComponentContainer><Components><ComponentData><TypeId>MyMultiTextPanelComponent</TypeId>"
            + "<Component xsi:type=\"MyObjectBuilder_MultiTextPanelComponent\"><TextPanelsContents><MySerializedTextPanelData>"
            + "<ChangeInterval>0</ChangeInterval><CurrentShownTexture>0</CurrentShownTexture><UpdateStartOfFirstTexture>"
            + stamp
            + "</UpdateStartOfFirstTexture>"
            + "</MySerializedTextPanelData></TextPanelsContents></Component></ComponentData>"
            + "<ComponentData><TypeId>MyHierarchyComponentBase</TypeId><Component xsi:type=\"MyObjectBuilder_HierarchyComponentBase\"><Children>"
            + Character(
                "MyObjectBuilder_EntityBase",
                " xsi:type=\"MyObjectBuilder_Character\"",
                pilotX
            )
            + "</Children></Component></ComponentData></Components></ComponentContainer>"
            + Character("Pilot", "", pilotX)
            + "</MyObjectBuilder_CubeBlock>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_ShipConnector\"><SubtypeName>ConnectorMedium</SubtypeName><EntityId>3</EntityId>"
            + connected
            + "<IsMaster>"
            + master
            + "</IsMaster></MyObjectBuilder_CubeBlock>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_ShipConnector\"><SubtypeName>ConnectorMedium</SubtypeName><EntityId>4</EntityId>"
            + "<IsMaster>"
            + master
            + "</IsMaster></MyObjectBuilder_CubeBlock>"
            + "</CubeBlocks></MyObjectBuilder_EntityBase>";
        string Report(List<string> found) => string.Join("; ", found);

        List<string> residuals = ImportRoundTrip.ResidualsOfXml(
            head + Grid("1130055", "true", "10.123456") + tail,
            head + Grid("1748007", "false", "10.123498") + tail
        );
        Assert(
            residuals.Count == 0,
            "a seated pilot's pose, an unconnected connector's IsMaster or an LCD's animation stamp was reported: "
                + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            head + Grid("1", "true", "10", "<ConnectedEntityId>7</ConnectedEntityId>") + tail,
            head + Grid("1", "false", "10", "<ConnectedEntityId>7</ConnectedEntityId>") + tail
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("IsMaster"),
            "a CONNECTED connector's master flag must stay validated, got: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            head
                + Character(
                    "MyObjectBuilder_EntityBase",
                    " xsi:type=\"MyObjectBuilder_Character\"",
                    "10"
                )
                + tail,
            head
                + Character(
                    "MyObjectBuilder_EntityBase",
                    " xsi:type=\"MyObjectBuilder_Character\"",
                    "11"
                )
                + tail
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("PositionAndOrientation/Position"),
            "a FREE character's pose must stay validated, got: " + Report(residuals)
        );

        // A slideshow's slide is re-derived from this node's clock; a static panel's is what Init restores.
        string Panel(string interval, string shown, string image) =>
            head
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_TextPanel\"><EntityId>2</EntityId><ComponentContainer><Components><ComponentData>"
            + "<TypeId>MyLcdSurfaceComponent</TypeId><Component xsi:type=\"MyObjectBuilder_LcdSurfaceComponent\"><TextPanelContent>"
            + "<ChangeInterval>"
            + interval
            + "</ChangeInterval><SelectedImages><string>LCD_SoF_Exploration</string><string>"
            + image
            + "</string></SelectedImages>"
            + "<CurrentShownTexture>"
            + shown
            + "</CurrentShownTexture></TextPanelContent></Component></ComponentData></Components></ComponentContainer>"
            + "</MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + tail;
        residuals = ImportRoundTrip.ResidualsOfXml(
            Panel("1", "0", "Danger"),
            Panel("1", "1", "Danger")
        );
        Assert(
            residuals.Count == 0,
            "a cycling panel's current slide was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Panel("0", "0", "Danger"),
            Panel("0", "1", "Danger")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("CurrentShownTexture"),
            "a STATIC panel's shown image must stay validated, got: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Panel("1", "0", "Danger"),
            Panel("1", "0", "Arrow")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("SelectedImages"),
            "a cycling panel's IMAGES must stay validated, got: " + Report(residuals)
        );

        // An Emotion Controller's panel image follows its emotion; the emotion stays compared.
        string Emotion(string emotion, string image, string other) =>
            head
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_EmotionControllerBlock\"><EntityId>2</EntityId><ComponentContainer><Components>"
            + "<ComponentData><TypeId>MyEmotionControllerComponent</TypeId><Component xsi:type=\"MyObjectBuilder_EmotionControllerComponent\">"
            + "<SelectedLCDsIds><long>2</long></SelectedLCDsIds><SelectedEmotionSubtype>"
            + emotion
            + "</SelectedEmotionSubtype></Component></ComponentData>"
            + "<ComponentData><TypeId>MyMultiTextPanelComponent</TypeId><Component xsi:type=\"MyObjectBuilder_MultiTextPanelComponent\"><TextPanelsContents>"
            + "<MySerializedTextPanelData><SelectedImages><string>"
            + image
            + "</string></SelectedImages></MySerializedTextPanelData></TextPanelsContents>"
            + "</Component></ComponentData></Components></ComponentContainer></MyObjectBuilder_CubeBlock>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_TextPanel\"><EntityId>3</EntityId><ComponentContainer><Components><ComponentData>"
            + "<TypeId>MyLcdSurfaceComponent</TypeId><Component xsi:type=\"MyObjectBuilder_LcdSurfaceComponent\"><TextPanelContent>"
            + "<SelectedImages><string>"
            + other
            + "</string></SelectedImages></TextPanelContent></Component></ComponentData></Components></ComponentContainer>"
            + "</MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + tail;
        residuals = ImportRoundTrip.ResidualsOfXml(
            Emotion("LCD_Emote_Neutral", "LCD_Emote_Neutral", "Danger"),
            Emotion("LCD_Emote_Neutral", "Online", "Danger")
        );
        Assert(
            residuals.Count == 0,
            "an Emotion Controller's output image was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Emotion("LCD_Emote_Neutral", "LCD_Emote_Neutral", "Danger"),
            Emotion("LCD_Emote_Happy", "Online", "Danger")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("SelectedEmotionSubtype"),
            "the controller's EMOTION must stay validated, got: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Emotion("LCD_Emote_Neutral", "LCD_Emote_Neutral", "Danger"),
            Emotion("LCD_Emote_Neutral", "LCD_Emote_Neutral", "Arrow")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("SelectedImages"),
            "an LCD the controller does NOT drive must stay validated, got: " + Report(residuals)
        );

        // A mod may rewrite the autopilot speed limit after Init; the rest of the autopilot stays compared.
        string Autopilot(string enabled, string limit) =>
            head
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_RemoteControl\"><SubtypeName>RivalAIRemoteControlLarge</SubtypeName><EntityId>2</EntityId>"
            + "<ComponentContainer><Components><ComponentData><TypeId>MyAutopilotComponent</TypeId><Component xsi:type=\"MyObjectBuilder_AutopilotComponent\">"
            + "<AutoPilotEnabled>"
            + enabled
            + "</AutoPilotEnabled><FlightMode>2</FlightMode><AutopilotSpeedLimit>"
            + limit
            + "</AutopilotSpeedLimit>"
            + "</Component></ComponentData></Components></ComponentContainer><IsUpdatedSave>true</IsUpdatedSave></MyObjectBuilder_CubeBlock>"
            + "</CubeBlocks></MyObjectBuilder_EntityBase>"
            + tail;
        residuals = ImportRoundTrip.ResidualsOfXml(
            Autopilot("true", "25"),
            Autopilot("true", "100")
        );
        Assert(
            residuals.Count == 0,
            "a mod-rewritten autopilot speed limit was reported: " + Report(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Autopilot("true", "25"),
            Autopilot("false", "100")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("AutoPilotEnabled"),
            "the autopilot's STATE must stay validated, got: " + Report(residuals)
        );
    }

    // -- antenna graph delta protocol (T-0154) -----------------------------

    /// <summary>
    /// The wire protocol between the antenna reports/publishes and their receivers is pure data:
    /// a delta applied to the sender's base must reproduce the sender's set and its digest, a delta
    /// applied to any other base must be caught by the digest, and the digest must not depend on
    /// order or on Origin (the authority rewrites it). Builders are opaque strings to the codec, so
    /// no engine is needed here.
    /// </summary>
    private static void AntennaDelta()
    {
        AntennaGraphEntry Entry(long id, string builder, string origin = "node-1", long grid = 0) =>
            new AntennaGraphEntry(origin, id, builder, grid);
        AntennaGraphEntry[] before =
        {
            Entry(1, "AAA", grid: 10),
            Entry(2, "BBB", grid: 10),
            Entry(3, "CCC", grid: 30),
        };
        AntennaGraphEntry[] after =
        {
            Entry(1, "AAA", grid: 10),
            Entry(2, "BBB-moved", grid: 10),
            Entry(4, "DDD", grid: 40),
        };

        // Digest: order-independent, Origin-independent, content-sensitive.
        long digest = AntennaGraphCodec.Digest(after);
        Assert(
            digest == AntennaGraphCodec.Digest(after.Reverse()),
            "antenna digest depends on order"
        );
        Assert(
            digest == AntennaGraphCodec.Digest(after.Select(x => x with { Origin = "wa-1" })),
            "antenna digest depends on Origin"
        );
        Assert(digest != AntennaGraphCodec.Digest(before), "antenna digest blind to content");
        Assert(
            digest
                != AntennaGraphCodec.Digest(
                    after.Select(x => x.AntennaEntityId == 4 ? x with { GridEntityId = 41 } : x)
                ),
            "antenna digest blind to GridEntityId"
        );
        Assert(
            AntennaGraphCodec.Digest(Array.Empty<AntennaGraphEntry>()) == 0,
            "empty set digest is not zero"
        );

        // Full message round trip carries revision and digest.
        AntennaGraphMessage full = AntennaGraphCodec.ReadMessage(
            AntennaGraphCodec.WriteFull(after, 7)
        );
        Assert(
            full.IsFull && full.Revision == 7 && full.Digest == digest && full.Antennas.Length == 3,
            "full antenna message round trip"
        );
        Assert(
            AntennaGraphCodec.Read(AntennaGraphCodec.Write(before)).Antennas.Length == 3,
            "legacy full read"
        );

        // Delta from before to after: 2 changed/new (2 moved, 4 new), 1 removed (3).
        AntennaGraphEntry[] upserts = { after[1], after[2] };
        string wire = AntennaGraphCodec.WriteDelta(upserts, new[] { 3L }, 6, 7, digest);
        AntennaGraphMessage delta = AntennaGraphCodec.ReadMessage(wire);
        Assert(
            !delta.IsFull
                && delta.Base == 6
                && delta.Revision == 7
                && delta.Upserts.Length == 2
                && delta.Removed.Length == 1,
            "delta antenna message round trip"
        );
        AntennaGraphEntry[] applied = AntennaGraphCodec.ApplyDelta(before, delta);
        Assert(
            applied.SequenceEqual(after.OrderBy(x => x.AntennaEntityId)),
            "delta apply does not reproduce the sender's set"
        );
        // The authority stamps Origin while applying; the digest must still match.
        AntennaGraphEntry[] stamped = AntennaGraphCodec.ApplyDelta(
            before,
            delta,
            x => x with { Origin = "node-9" }
        );
        Assert(stamped.Count(x => x.Origin == "node-9") == 2, "delta apply map not applied");
        // Removing an id the base never had is a no-op, and the digest still matches.
        string wireUnknownRemoval = AntennaGraphCodec.WriteDelta(
            upserts,
            new[] { 3L, 99L },
            6,
            7,
            digest
        );
        Assert(
            AntennaGraphCodec
                .ApplyDelta(before, AntennaGraphCodec.ReadMessage(wireUnknownRemoval))
                .SequenceEqual(applied),
            "unknown removal is not a no-op"
        );
        // Wrong base: the same delta on a base that already moved antenna 1 must be caught.
        AntennaGraphEntry[] drifted = { Entry(1, "AAA-elsewhere", grid: 10), before[1], before[2] };
        AssertThrows(
            () => AntennaGraphCodec.ApplyDelta(drifted, delta),
            "delta digest mismatch not detected"
        );
        // Malformed deltas are refused at the codec.
        AssertThrows(
            () =>
                AntennaGraphCodec.ReadMessage(
                    AntennaGraphCodec.WriteDelta(upserts, new[] { 2L }, 6, 7, digest)
                ),
            "upsert and removal of the same id accepted"
        );
        AssertThrows(
            () =>
                AntennaGraphCodec.ReadMessage(
                    AntennaGraphCodec.WriteDelta(upserts, new long[0], 7, 7, digest)
                ),
            "delta with revision <= base accepted"
        );
        AssertThrows(
            () => AntennaGraphCodec.ApplyDelta(before, full),
            "full message accepted as a delta"
        );
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void AssertThrows(Action action, string message)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }
}
