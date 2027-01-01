using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    private sealed class TestLobbyZone : MySafeZone
    {
        public override void InitComponents() => InitComponentsForTesting();
    }

    // A planet entry from the medical screen carries the planet's id without NewIdentity; it must spawn locally rather
    // than wait for a medical room with that id that never exists.
    private static void PlanetRespawnLocal()
    {
        const long planet = 6261090881314925117,
            medical = 72057603735167665;
        bool IsPlanet(long id) => id == planet;
        bool Local(long entity, bool newIdentity) =>
            RespawnRegistryService.SpawnsLocally(
                new() { RespawnEntityId = entity, NewIdentity = newIdentity },
                IsPlanet
            );
        if (!Local(planet, false) || !Local(planet, true))
            throw new InvalidOperationException("Planet respawn was sent to arbitration");
        if (Local(medical, false))
            throw new InvalidOperationException("Medical room respawn skipped arbitration");
        if (!Local(0, false) || !Local(medical, true))
            throw new InvalidOperationException("Vanilla respawn was sent to arbitration");
    }

    private static void LobbyEntry()
    {
        var lobby = new AdminSafeZones.Lobby(101, 202, []);
        const ulong player = 90011;
        var guests = new Dictionary<ulong, PlayerAccessLobby>
        {
            [player] = new(101, 0, 0, 0, false),
        };
        bool denied = false;
        var departure = new MyTuple<ulong, Action>(player, () => denied = true);
        AdminSafeZones.ApplyDeparturePolicy(departure, guests);
        if (!denied)
            throw new InvalidOperationException("Guest pad departure was allowed");
        denied = false;
        guests.Clear();
        AdminSafeZones.ApplyDeparturePolicy(departure, guests);
        if (denied)
            throw new InvalidOperationException("Ordinary pad departure was denied");
        var zone = new TestLobbyZone { Shape = MySafeZoneShape.Sphere, Radius = 10 };
        var centre = zone.PositionComp.GetPosition();
        if (
            !AdminSafeZones.InsideAccessLobby(zone, centre + Vector3D.Up * 9, centre)
            || AdminSafeZones.InsideAccessLobby(zone, centre + Vector3D.Up * 11, centre)
            || AdminSafeZones.InsideAccessLobby(null, centre + Vector3D.Up * 3, centre)
        )
            throw new InvalidOperationException("Incorrect guest movement boundary");
        var leave = new AdminSafeZones.Request(
            "Travel",
            101,
            Player: player,
            Trip: new(1, 100, true)
        );
        var enter = leave with { Trip = new(2, 50, false) };
        if (
            AdminSafeZones.ReadSet("""{"Generation":1,"Version":5,"Zones":[]}""").Lobby != null
            || AdminSafeZones.ChangeLobbyAccess(ref lobby, leave with { Id = 303 })
            || !AdminSafeZones.ChangeLobbyAccess(ref lobby, leave)
            || !lobby.Travel[player].Departed
        )
            throw new InvalidOperationException("Invalid lobby migration or departure state");

        lobby = AdminSafeZones
            .ReadSet(JsonSerializer.Serialize(new AdminSafeZones.Set(1, 6, [], lobby)))
            .Lobby;
        if (
            !lobby.Travel[player].Departed
            || AdminSafeZones.ChangeLobbyAccess(ref lobby, leave)
            || !AdminSafeZones.ChangeLobbyAccess(ref lobby, enter)
            || AdminSafeZones.ChangeLobbyAccess(ref lobby, leave)
            || lobby.Travel[player].Departed
        )
            throw new InvalidOperationException(
                "Lobby return or replay after recovery changed admission"
            );
    }

    private static void LobbyRespawnDeparture()
    {
        var lobby = new AdminSafeZones.Lobby(101, 202, [], MoveRevision: 3);
        var departure = new AdminSafeZones.Request(
            "Travel",
            lobby.Grid,
            Player: 90011,
            Trip: new(1, 100, true)
        );
        var unchanged = new AdminSafeZones.Set(1, 5, [], lobby);
        if (AdminSafeZones.LobbyExitConfirmed(unchanged, 3, departure))
            throw new InvalidOperationException(
                "Respawn departure was confirmed before the trip was recorded"
            );

        if (!AdminSafeZones.ChangeLobbyAccess(ref lobby, departure))
            throw new InvalidOperationException(
                "The World Authority did not record the respawn departure"
            );
        var recorded = new AdminSafeZones.Set(1, 6, [], lobby);
        string acknowledged = null;
        var outbox = new List<AdminSafeZones.Queued> { new(departure, Guid.NewGuid()) };
        if (
            !AdminSafeZones.FlushOutbox(
                outbox,
                (_, _) => throw new TimeoutException(),
                _ => { },
                (_, result) => acknowledged = result
            )
            || acknowledged != null
            || outbox.Count != 1
        )
            throw new InvalidOperationException("The departure was acknowledged after a timeout");
        if (
            AdminSafeZones.FlushOutbox(
                outbox,
                (_, _) => JsonSerializer.Serialize(recorded),
                _ => { },
                (_, result) => acknowledged = result
            )
            || acknowledged == null
            || outbox.Count != 0
            || !AdminSafeZones.LobbyExitConfirmed(
                AdminSafeZones.ReadSet(acknowledged),
                3,
                departure
            )
            || AdminSafeZones.LobbyExitConfirmed(recorded, 4, departure)
            || AdminSafeZones.LobbyExitConfirmed(recorded with { Generation = 2 }, 3, departure)
            || AdminSafeZones.LobbyExitConfirmed(recorded, 3, departure with { Player = 90012 })
        )
            throw new InvalidOperationException("Incorrect respawn departure acknowledgement");
    }

    private static void TeleporterPadLinks()
    {
        var empty = AdminSafeZones.ReadSet("""{"Generation":1,"Version":5,"Zones":[]}""");
        var links = empty.PadLinks ?? new Dictionary<long, long>();
        var first = new AdminSafeZones.Request("LinkPads", 11, OtherPad: 22);
        if (
            !AdminSafeZones.ChangePadLinks(links, first)
            || AdminSafeZones.ChangePadLinks(links, first)
        )
            throw new InvalidOperationException(
                "Creating or retrying the link did not preserve the pair"
            );

        var restored = AdminSafeZones
            .ReadSet(JsonSerializer.Serialize(empty with { PadLinks = links }))
            .PadLinks;
        if (restored.Count != 2 || restored[11] != 22 || restored[22] != 11)
            throw new InvalidOperationException(
                "The saved link was not restored in both directions"
            );

        void CheckRefused(AdminSafeZones.Request request)
        {
            try
            {
                AdminSafeZones.ChangePadLinks(restored, request);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            throw new InvalidOperationException("Conflicting link edit was accepted");
        }

        CheckRefused(first with { Id = 33 });
        var unlink = first with { Op = "UnlinkPads", Id = 22, OtherPad = 11 };
        if (!AdminSafeZones.ChangePadLinks(restored, unlink) || restored.Count != 0)
            throw new InvalidOperationException("Unlinking the destination left a route behind");

        AdminSafeZones.ChangePadLinks(restored, first with { OtherPad = 33 });
        CheckRefused(unlink);
        if (restored.Count != 2 || restored[11] != 33 || restored[33] != 11)
            throw new InvalidOperationException("The stale unlink changed the newer pair");
    }

    /// <summary>SE-2947: the reports of 512 zones over a node and a World Authority restart, a lost report and an edit.
    /// Each case ends with the receiver holding the sender's zones, and an unchanged second costs no zone settings.</summary>
    private static void CheckBlockZoneReport()
    {
        const int count = 512;
        var rows = new SafeZoneLedgerService.Zone[count];
        var images = new BlockZoneReplicas.Image[count];
        string xml = AdminSafeZones.ToXml(
            new MyObjectBuilder_SafeZone { Enabled = true, Radius = 50 }
        );
        for (int i = 0; i < count; i++)
        {
            rows[i] = new SafeZoneLedgerService.Zone(i + 1, 21, 22).At(
                new Vector3D(i * 1000.4, -350000.6, 0)
            );
            images[i] = new BlockZoneReplicas.Image(i + 1, 1, i, 0, 0, 50, xml);
        }
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("block-zone-report: " + message);
        }
        var source = new SafeZoneLedgerService.ReportSource();
        var receiver = new SafeZoneLedgerService.OriginState();
        int largest = 0;
        // Sends until nothing is left out, and returns the characters sent.
        int Send(bool full = false, bool lost = false)
        {
            int total = 0;
            bool more;
            do
            {
                string payload = JsonSerializer.Serialize(
                    source.Next("node-1", rows, images, full, out more)
                );
                total += payload.Length;
                largest = Math.Max(largest, payload.Length);
                full = false;
                var report = SafeZoneLedgerService.Read(payload);
                if (!lost)
                    Check(receiver.Apply(report), "a report on top of the one before is refused");
            } while (more);
            return total;
        }
        bool Same() =>
            receiver.Zones.SequenceEqual(rows)
            && receiver.Copies.Count == images.Length
            && images.All(image =>
                receiver.Copies.TryGetValue(image.Block, out var copy) && copy == image
            );

        int first = Send(full: true);
        Check(Same(), "the full report lost a zone");
        int idle = Send();
        Check(Same() && idle < 200, $"an unchanged second costs {idle} characters");

        images[7] = images[7] with { Xml = xml + " " };
        int edit = Send();
        Check(Same() && edit < first / 5, $"one edited zone costs {edit} of {first} characters");

        images = images.Skip(1).ToArray();
        rows = rows.Skip(1).ToArray();
        Send();
        Check(Same(), "a zone switched off stays at the receiver");

        // SE-3048: a zone's center reaches the receiver, a row of an older build has none, and an offline unit's row
        // without one gets the center of the unit's largest grid.
        var center = receiver.Zones[1].Center;
        Check(center == new Vector3D(2001, -350001, 0), $"a zone's center arrives as {center}");
        const string old = "[{\"i\":1,\"o\":21,\"b\":22}]";
        double[][] spheres = { new double[] { 1, 1, 1, 5 }, new double[] { 100, 200, 300, 50 } };
        Check(
            OfflineUnitService.ReadZones(old, null).Single()
                == new SafeZoneLedgerService.Zone(1, 21, 22)
                && OfflineUnitService.ReadZones(old, spheres).Single().Center
                    == new Vector3D(100, 200, 300)
                && OfflineUnitService
                    .ReadZones(JsonSerializer.Serialize(rows.Take(1)), spheres)
                    .Single() == rows[0],
            "an offline unit's zone center"
        );

        // A lost report: the next one, also an idle one, is refused until a full report comes.
        images[9] = images[9] with
        {
            Xml = xml + "  ",
        };
        Send(lost: true);
        var next = source.Next("node-1", rows, images, false, out _);
        Check(next.Zones == null && !receiver.Apply(next), "a lost report goes unnoticed");
        Send(full: true);
        Check(Same(), "the full report after a lost one is wrong");

        // A new World Authority knows nothing; its snapshot brings a node that missed it up to date.
        receiver = new SafeZoneLedgerService.OriginState();
        Check(
            !receiver.Apply(source.Next("node-1", rows, images, false, out _)),
            "a new World Authority accepts a report without its base"
        );
        Send(full: true);
        var replica = new SafeZoneLedgerService.OriginState();
        Check(
            replica.Apply(receiver.Full("node-1"))
                && replica.Copies.Count == images.Length
                && replica.Apply(source.Next("node-1", rows, images, false, out _)),
            "a snapshot does not continue with the node's next report"
        );

        // A restarted node starts over.
        source = new SafeZoneLedgerService.ReportSource();
        images = images.Take(3).ToArray();
        rows = rows.Take(3).ToArray();
        Send(full: true);
        Check(Same(), "a restarted node's zones are wrong");
        Check(
            largest <= SafeZoneLedgerService.MaxReportLength / 2,
            $"a report of {largest} characters"
        );
        // More settings than one report takes: a full one comes in parts, and no zone may be missing in between, at the
        // World Authority, at a node, or at a node that takes the snapshot of a new World Authority half way.
        string large = AdminSafeZones.ToXml(
            new MyObjectBuilder_SafeZone
            {
                Enabled = true,
                Radius = 50,
                Players = Enumerable.Range(0, 200).Select(i => 144115188075855872L + i).ToArray(),
            }
        );
        images = Enumerable
            .Range(0, 100)
            .Select(i => new BlockZoneReplicas.Image(i + 1, 1, i, 0, 0, 50, large))
            .ToArray();
        rows = images.Select(x => new SafeZoneLedgerService.Zone(x.Block, 21, 22)).ToArray();
        Check(images.Sum(x => x.Xml.Length) > 2 * SafeZoneLedgerService.MaxReportXml, "too small");
        Send(full: true);
        Check(Same(), "zones over the size of a report are wrong");
        replica = new SafeZoneLedgerService.OriginState();
        replica.Apply(receiver.Full("node-1"));
        var successor = new SafeZoneLedgerService.OriginState();
        var part = source.Next("node-1", rows, images, full: true, out bool rest);
        Check(rest && receiver.Apply(part) && successor.Apply(part), "a full report has one part");
        Check(
            Same(),
            $"half a full report leaves {receiver.Copies.Count} of {images.Length} zones"
        );
        Check(
            replica.Apply(successor.Full("node-1")) && replica.Copies.Count == images.Length,
            $"a new World Authority's snapshot leaves {replica.Copies.Count} of {images.Length} zones"
        );
        images[^1] = images[^1] with { Xml = large + " " };
        Send();
        Check(Same(), "the rest of a full report is wrong");

        // One zone the World Authority would refuse must not hold up the others.
        images[0] = images[0] with
        {
            Xml = new string('<', SafeZoneLedgerService.MaxReportLength / 4),
        };
        Send();
        images = images.Skip(1).ToArray();
        Check(
            receiver.Copies.Count == images.Length
                && images.All(x => receiver.Copies[x.Block] == x),
            "a zone too large to report"
        );
        Console.WriteLine(
            $"Block safe zones: {count} zones, full {first} characters, largest report {largest}, "
                + $"idle {idle}, one edit {edit}"
        );
    }

    /// <summary>
    /// #1273 (race F31): node A's Set(Z) is applied at the World Authority but its answer is lost, node B's Remove(Z)
    /// follows, then A's outbox retries. The World Authority side is the real command ledger in front of the real set
    /// change, on a set of the test's own. Green: the retry goes under the queued operation id, the ledger answers it
    /// from the first attempt, and Z stays removed. KNOWN POSITIVE: the same sequence with a new id per attempt (the
    /// code before #1273) brings Z back. The answer is offered while the change is still queued, so the game thread
    /// cannot apply an older set in between.
    /// </summary>
    private static void AdminSafeZoneRetry()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("admin-safezone-retry: " + message);
        }
        const long Z = 0x7E57_0000_0127_3001;
        string zoneXml = AdminSafeZones.ToXml(
            new MyObjectBuilder_SafeZone
            {
                EntityId = Z,
                SafeZoneBlockId = 0,
                Radius = 50,
            }
        );

        bool Run(bool freshIdPerAttempt, out List<Guid> attempts)
        {
            var zones = new SortedDictionary<long, string>();
            long version = 0;
            string WorldAuthority(AdminSafeZones.Request request, Guid operationId)
            {
                GlobalCommandResult result = GlobalCommandLedger.Execute(
                    GlobalCommandLedger.AdminSafeZonesSubsystem,
                    operationId,
                    JsonSerializer.Serialize(request),
                    () =>
                    {
                        if (AdminSafeZones.Change(zones, request))
                            version++;
                        return new GlobalCommandResult(true, version.ToString(), string.Empty);
                    }
                );
                if (!result.Success)
                    throw new InvalidOperationException(result.Error);
                return GlobalCommandLedger.ZoneReply(result, () => version.ToString()).Payload;
            }

            var outbox = new List<AdminSafeZones.Queued>
            {
                new AdminSafeZones.Queued(
                    new AdminSafeZones.Request("Set", Z, zoneXml),
                    Guid.NewGuid()
                ),
            };
            var sent = new List<Guid>();
            bool dropAnswer = true;
            string Send(AdminSafeZones.Request request, Guid operationId)
            {
                Guid id = freshIdPerAttempt ? Guid.NewGuid() : operationId;
                sent.Add(id);
                string answer = WorldAuthority(request, id);
                if (dropAnswer)
                    throw new TimeoutException("World Authority command timed out");
                return answer;
            }
            var offered = new List<string>();
            void Offer(string payload)
            {
                Check(
                    Monitor.IsEntered(AdminSafeZones.Gate) && outbox.Count == 1,
                    "the answer is offered while the change is still queued"
                );
                offered.Add(payload);
            }

            Check(
                AdminSafeZones.FlushOutbox(outbox, Send, Offer),
                "a lost answer defers the flush"
            );
            Check(
                outbox.Count == 1 && offered.Count == 0 && zones.ContainsKey(Z),
                "A's Set applied at the World Authority, still queued at A"
            );
            WorldAuthority(new AdminSafeZones.Request("Remove", Z), Guid.NewGuid());
            Check(!zones.ContainsKey(Z) && version == 2, "B's Remove applied after A's Set");
            dropAnswer = false;
            Check(!AdminSafeZones.FlushOutbox(outbox, Send, Offer), "the retry is answered");
            Check(
                outbox.Count == 0 && offered.Count == 1,
                "the answered change leaves the outbox once"
            );
            attempts = sent;
            if (!freshIdPerAttempt)
                Check(
                    offered[0] == "2",
                    "the retry returns the newer set after Remove (version 2), got " + offered[0]
                );
            return zones.ContainsKey(Z);
        }

        Check(!Run(false, out List<Guid> attempts), "Z stays removed after A's retry");
        Check(
            attempts.Count == 2 && attempts[0] == attempts[1],
            "both attempts go under the queued operation id"
        );
        Check(
            Run(true, out attempts),
            "KNOWN POSITIVE: a new operation id per attempt brings Z back"
        );
    }
}
