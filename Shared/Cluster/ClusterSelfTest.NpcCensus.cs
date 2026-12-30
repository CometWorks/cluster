using System;
using System.Text;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// #1354 NPC census and sweep, the pure parts: the registry's census answer parses (the 64-bit ids exactly), Count
    /// counts within the radius and answers -1 without a snapshot or past the 60 s age limit (mod-mes then refuses
    /// the spawn), the online-only count (DF-712), the removal limits (the gap factor shortens, never lengthens), and the npc.* knobs.
    /// </summary>
    private static void NpcCensusRules()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("npc-census: " + message);
        }
        // The registry's answer (ClusterRegistry/NpcCensus.cs, System.Text.Json of NpcCensus).
        byte[] answer = Encoding.UTF8.GetBytes(
            "{\"ageSeconds\":2.5,\"online\":2,\"offline\":1,\"grids\":["
                + "{\"id\":144115188075855873,\"x\":0,\"y\":0,\"z\":0,\"u\":10,\"s\":0},"
                + "{\"id\":2,\"x\":3000,\"y\":0,\"z\":0,\"u\":20,\"s\":0},"
                + "{\"id\":3,\"x\":0,\"y\":-9000,\"z\":0,\"u\":1800,\"k\":\"keep\",\"o\":true,\"s\":1},"
                + "{\"id\":4,\"x\":0,\"y\":0,\"z\":0,\"u\":250,\"k\":\"unowned\"}]}"
        );
        NpcCensusService.Snapshot snapshot = NpcCensusService.Parse(answer, answeredAt: 1000);
        Check(
            snapshot.Online == 2 && snapshot.Offline == 1 && snapshot.X.Length == 3,
            "online, offline and rows read"
        );
        Check(
            snapshot.Unvisited[144115188075855873] == 10 && snapshot.Unvisited[3] == 1800,
            "unvisited seconds by exact 64-bit id"
        );
        Check(snapshot.Unvisited[4] == 250, "#1379: an unowned row carries its unvisited seconds");
        Check(
            NpcCensusService.Count(snapshot, 1000, 0, 0, 0, 3000) == 2,
            "radius 3000 m holds the grid at the centre and the one at 3000 m"
        );
        Check(
            NpcCensusService.Count(snapshot, 1000, 0, 0, 0, 2999) == 1,
            "radius 2999 m holds only the centre one, not the unowned row there"
        );
        Check(
            NpcCensusService.Count(snapshot, 1000, 0, -9000, 0, 1) == 1,
            "the offline partition's grid counts"
        );
        Check(
            NpcCensusService.Count(snapshot, 1000, 1e6, 0, 0, 1000) == 0,
            "an empty cell counts 0, not unknown"
        );
        // SE-2130: the encounters in a box, and the spawn MES's record names
        Check(
            snapshot.CountEncounters(new double[] { 0, -9000, 0, 3000, 1, 1 }) == 2
                && snapshot.CountEncounters(new double[] { 0, 0, 0, 3001, 1, 1 }) == 1
                && snapshot.CountEncounters(new double[] { 1, 0, 0, 3000, 1, 1 }) == 0,
            "two grids of one spawn count once, a grid on the upper side is outside"
        );
        static string Record(string group, string identifier)
        {
            using var stream = new System.IO.MemoryStream();
            void Text(int field, string text)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                if (field > 15)
                    stream.WriteByte((byte)((field << 3 | 2) & 0x7F | 0x80));
                stream.WriteByte((byte)(field > 15 ? field >> 4 : field << 3 | 2));
                stream.WriteByte((byte)bytes.Length);
                stream.Write(bytes);
            }
            stream.Write(new byte[] { 3 << 3, 2 }); // SpawnType
            Text(4, group);
            if (identifier != null)
                Text(28, identifier);
            return Convert.ToBase64String(stream.ToArray());
        }
        long at = new DateTime(2081, 1, 5, 11, 22, 33, 444).Ticks / TimeSpan.TicksPerMillisecond;
        Check(
            MesUnits.SpawnOf(Record("Pirate:Base", "20810105112233444-17"))
                == at + ":17:Pirate:Base",
            "MES's record gives the spawn's time, number and group"
        );
        Check(
            MesUnits.SpawnOf(Record("X", null)) == MesUnits.Emptied
                && MesUnits.SpawnOf(Record("X", "")) == MesUnits.Emptied,
            "a record without an identifier is an emptied one"
        );
        Check(
            MesUnits.SpawnOf(Record("X", "bad-1")) == ""
                && MesUnits.SpawnOf("????") == ""
                && MesUnits.SpawnOf("IgU=") == ""
                && MesUnits.SpawnOf((string)null) == "",
            "a damaged record and no record give no spawn"
        );
        var rows = MesUnits.SpawnsOfRows(
            new System.Collections.Generic.Dictionary<long, string>
            {
                [1] = "a",
                [2] = "",
                [3] = "b",
            },
            new System.Collections.Generic.HashSet<long> { 1, 2 }
        );
        Check(rows(1) == "a" && rows(2) == "b", "a subgrid's record goes to the row without one");
        // DF-712: the online count leaves the offline partition's grid out, and keeps the -1 rule
        Check(
            NpcCensusService.Count(
                snapshot,
                1000,
                0,
                0,
                0,
                double.PositiveInfinity,
                onlineOnly: true
            ) == 2
                && NpcCensusService.Count(snapshot, 1000, 0, 0, 0, double.PositiveInfinity) == 3,
            "online only: 2 of the 3 NPC grids"
        );
        Check(
            NpcCensusService.Count(snapshot, 1000, 0, -9000, 0, 1, onlineOnly: true) == 0,
            "online only: the offline grid does not count"
        );
        Check(
            NpcCensusService.Count(null, 1000, 0, 0, 0, 3000, onlineOnly: true) == -1,
            "online only: no snapshot yet is unknown (-1)"
        );
        Check(
            Math.Abs(snapshot.Age(1000 + 4000) - 6.5) < 1e-9,
            "age = the registry's 2.5 s + 4 s since the answer"
        );
        Check(
            NpcCensusService.Count(snapshot, 1000 + 57_500, 0, 0, 0, 3000) == 2,
            "57.5 s since the answer = 60 s old: still known"
        );
        Check(
            NpcCensusService.Count(snapshot, 1000 + 57_600, 0, 0, 0, 3000) == -1,
            "older than 60 s: unknown (-1), mod-mes fails closed"
        );
        Check(
            NpcCensusService.Count(null, 1000, 0, 0, 0, 3000) == -1,
            "no snapshot yet: unknown (-1)"
        );

        Check(
            UnvisitedNpcSweeper.RemovalLimitSeconds(30, 4, inGap: false) == 1800,
            "30 min outside the gap bands"
        );
        Check(
            UnvisitedNpcSweeper.RemovalLimitSeconds(30, 4, inGap: true) == 450,
            "30 min / 4 inside a gap band"
        );
        Check(
            UnvisitedNpcSweeper.RemovalLimitSeconds(30, 0.5, inGap: true) == 1800,
            "a factor below 1 never lengthens the gap limit"
        );
        Check(
            NpcCensusService.SweepableFaction(true, true)
                && !NpcCensusService.SweepableFaction(true, false)
                && !NpcCensusService.SweepableFaction(false, true)
                && !NpcCensusService.SweepableFaction(null, true),
            "only a default faction made up entirely of NPCs is eligible for the NPC sweep"
        );
        var lobby = new AdminSafeZones.Set(3, 1, [], new(101, 202, []));
        Check(
            AdminSafeZones.LobbyCleanupBlocker(101, lobby, 3) != null
                && AdminSafeZones.LobbyCleanupBlocker(102, lobby, 3) == null
                && AdminSafeZones.LobbyCleanupBlocker(101, lobby with { Lobby = null }, 3) == null
                && AdminSafeZones.LobbyCleanupBlocker(101, null, 3) != null
                && AdminSafeZones.LobbyCleanupBlocker(102, lobby, 4) != null,
            "cleanup waits for the current authority snapshot and protects the registered lobby grid"
        );
        // #1379: which rule takes which kind (npc 30 min, unowned 5 min, a static unowned grid only when asked, kept never).
        Check(
            UnvisitedNpcSweeper.RemovalMinutes(
                NpcCensusService.GridKind.Npc,
                isStatic: true,
                30,
                5,
                false
            ) == 30,
            "an NPC grid, static or not: npc.*"
        );
        Check(
            UnvisitedNpcSweeper.RemovalMinutes(
                NpcCensusService.GridKind.Unowned,
                isStatic: false,
                30,
                5,
                false
            ) == 5,
            "a dynamic unowned grid: cleanup.unownedMinutes"
        );
        Check(
            UnvisitedNpcSweeper.RemovalMinutes(
                NpcCensusService.GridKind.Unowned,
                isStatic: true,
                30,
                5,
                false
            ) == 0
                && UnvisitedNpcSweeper.RemovalMinutes(
                    NpcCensusService.GridKind.Unowned,
                    isStatic: true,
                    30,
                    5,
                    true
                ) == 5,
            "a static unowned grid only with unownedStatic"
        );
        Check(
            UnvisitedNpcSweeper.RemovalMinutes(
                NpcCensusService.GridKind.Keep,
                isStatic: false,
                30,
                5,
                true
            ) == 0
                && UnvisitedNpcSweeper.RemovalMinutes(
                    NpcCensusService.GridKind.Player,
                    isStatic: false,
                    30,
                    5,
                    true
                ) == 0,
            "kept and player grids never"
        );
        Check(
            ClusterConfig.DefaultOf("npc.sweepKeepFactions") == "OCT"
                && ClusterConfig.DefaultOf("cleanup.keepTradeStations") == "true"
                && ClusterConfig.DefaultOf("cleanup.unownedMinutes") == "5"
                && ClusterConfig.DefaultOf("cleanup.unownedVisitRadius") == "200"
                && ClusterConfig.DefaultOf("cleanup.unownedStatic") == "false"
                && ClusterConfig.DefaultOf("cleanup.unownedStaticKeepBlocks") == ""
                && ClusterConfig.DefaultOf("npc.sweepMaxRemovals") == "50",
            "cleanup.* defaults"
        );
        Check(
            ClusterConfig.Normalize("npc.sweepKeepFactions", " OCT , SPRT,,") == "OCT,SPRT"
                && ClusterConfig.Normalize("npc.sweepKeepFactions", "") == "",
            "npc.sweepKeepFactions is a tag list, empty allowed"
        );
        Check(
            ClusterConfig.DefaultOf("npc.offlineKeepFactions") == "OAB"
                && ClusterConfig.Normalize("npc.offlineKeepFactions", " OAB , SPRT,,")
                    == "OAB,SPRT",
            "the offline cleanup keeps the ships players abandoned"
        );
        Check(
            ClusterConfig.DefaultOf("npc.installationMinutes") == "240"
                && ClusterConfig.DefaultOf("npc.installationVisitRadius") == "300"
                && ClusterConfig.Normalize("npc.installationVisitRadius", "300.5") == "300.5",
            "npc.installation* defaults"
        );
        // SE-2487: A and C are 280 m apart (gap 260 m), B 400 m from A (gap 380 m) but 120 m from C: one installation. D is
        // 380 m from the rest's nearest grid: its own.
        int[] installations = UnvisitedNpcSweeper.Installations(
            [
                new BoundingSphereD(new Vector3D(0, 0, 0), 10),
                new BoundingSphereD(new Vector3D(400, 0, 0), 10),
                new BoundingSphereD(new Vector3D(280, 0, 0), 10),
                new BoundingSphereD(new Vector3D(800, 0, 0), 10),
            ],
            300
        );
        Check(
            installations[0] == installations[1]
                && installations[1] == installations[2]
                && installations[3] != installations[0],
            "an installation is the static NPC grids within the installation radius of each other, chains too"
        );
        Check(
            ClusterConfig.Normalize("cleanup.unownedStaticKeepBlocks", " TradeLaneComputer ,,")
                == "TradeLaneComputer",
            "cleanup.unownedStaticKeepBlocks is a subtype list"
        );
        bool badTag = false;
        try
        {
            ClusterConfig.Normalize("npc.sweepKeepFactions", "OCT;SPRT");
        }
        catch (ArgumentException)
        {
            badTag = true;
        }
        Check(badTag, "a faction tag list refuses separators other than commas");

        Check(
            ClusterConfig.DefaultOf("npc.sweepSeconds") == "60"
                && ClusterConfig.DefaultOf("npc.unvisitedMinutes") == "30"
                && ClusterConfig.DefaultOf("npc.visitRadius") == "auto"
                && ClusterConfig.DefaultOf("npc.gapRemovalFactor") == "4",
            "npc.* defaults"
        );
        Check(
            ClusterConfig.Normalize("npc.visitRadius", "AUTO") == "auto"
                && ClusterConfig.Normalize("npc.visitRadius", "2500.5") == "2500.5",
            "npc.visitRadius takes auto or metres"
        );
        Check(
            ClusterConfig.Normalize("npc.gapRemovalFactor", "2.5") == "2.5",
            "npc.gapRemovalFactor takes a decimal"
        );
        bool refused = false;
        try
        {
            ClusterConfig.Normalize("npc.unvisitedMinutes", "0.5");
        }
        catch (ArgumentException)
        {
            refused = true;
        }
        Check(refused, "npc.unvisitedMinutes is whole minutes");
        var slots = new System.Collections.Generic.Dictionary<string, object>();
        NpcCensusService.Publish(clustered: false, slots.Add);
        Check(slots.Count == 0, "a server without a registry publishes no census slot");
        NpcCensusService.Publish(clustered: true, slots.Add);
        Check(slots.Count == 5, "a cluster node publishes five");
        if (ClusterRuntime.IsClustered)
            Check(
                AppDomain.CurrentDomain.GetData(NpcCensusService.CountSlot)
                    is Func<double, double, double, double, int>
                    && AppDomain.CurrentDomain.GetData(NpcCensusService.AgeSlot) is Func<double>
                    && AppDomain.CurrentDomain.GetData(NpcCensusService.OnlineCountSlot)
                        is Func<double, double, double, double, int>
                    && AppDomain.CurrentDomain.GetData(NpcCensusService.EncountersSlot)
                        is Func<double[], int>
                    && AppDomain.CurrentDomain.GetData(NpcCensusService.ReserveSlot)
                        is Func<double[], int, System.Threading.Tasks.Task<int>>,
                "a cluster node publishes the census slots"
            );
    }
}
