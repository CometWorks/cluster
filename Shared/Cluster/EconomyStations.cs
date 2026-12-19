using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.Game.World.Generator;
using VRage.Game;
using VRage.Game.ModAPI;

namespace ClusterPlugin;

/// <summary>
/// The NPC trade stations of a cluster world.
/// <para>
/// Vanilla places a world's stations once, when its NPC factions are made, and only around the planets that exist
/// then. A world whose planets came later has nothing but deep-space stations, scattered through
/// <c>StationsDistanceInnerRadius</c> and so ~1,000 km from anyone; a station is only built when something comes
/// within 15 km of it, so none ever is. <c>economy.regenerateStations</c> places them again on the World Authority:
/// raising it above the run recorded in the world (<see cref="MarkerFile"/>) drops every station not yet built and
/// lets vanilla place a new set around the planets loaded now. The faction snapshot carries them to every node.
/// </para>
/// <para>
/// A station is built by whichever regular node holds the player who comes near it, and vanilla records the grid in
/// that node's faction state only. The World Authority's snapshot then put it back to "not built" there, and any node
/// would build it again. A node now reports each station it built (<see cref="Subsystem"/>), keeps the grid it built
/// while the report is on its way, and the World Authority records the first report for each station.
/// </para>
/// <para>
/// The economy tick, which refills a built station's reactors, tanks and so on, runs on the World Authority, which
/// holds no grids. A regular node now refills the stations whose grid it holds on the same period.
/// </para>
/// </summary>
internal static class EconomyStations
{
    internal const string Subsystem = "economy-stations";
    internal const string MarkerFile = "cluster-economy-stations.txt";
    private const double ReportMilliseconds = 2000;

    private static int m_checkedRun;
    private static double m_nextReport;
    private static double m_nextRefill;

    public static void Install() =>
        GlobalStateChannel.RegisterAuthorityHandler(Subsystem, RecordAtAuthority);

    /// <summary>Game thread, every tick.</summary>
    public static void Update()
    {
        if (!ClusterRuntime.IsClustered || MySession.Static?.Ready != true)
            return;
        if (!MySession.Static.Settings.EnableEconomy)
            return;
        if (ClusterRuntime.IsWorldAuthority)
        {
            RegenerateIfAsked();
            return;
        }
        double now = ClusterRuntime.LocalMilliseconds;
        if (now >= m_nextReport)
        {
            m_nextReport = now + ReportMilliseconds;
            ReportBuilt();
        }
        if (now >= m_nextRefill)
        {
            m_nextRefill =
                now + Math.Max(60, MySession.Static.Settings.EconomyTickInSeconds) * 1000.0;
            RefillLocal();
        }
    }

    // ---- World Authority: regeneration ----

    private static void RegenerateIfAsked()
    {
        int run = ClusterConfig.GetInt("economy.regenerateStations");
        if (run <= 0 || run == m_checkedRun)
            return;
        m_checkedRun = run;
        string marker = Path.Combine(MySession.Static.CurrentPath, MarkerFile);
        int done = 0;
        try
        {
            if (File.Exists(marker))
                int.TryParse(
                    File.ReadAllText(marker).Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out done
                );
        }
        catch (Exception exception)
        {
            Log("regenerate skipped=true reason=marker_unreadable error=" + exception.Message);
            return;
        }
        if (done >= run)
            return;
        string refusal = Regenerate(out string summary);
        if (refusal != null)
        {
            Log("regenerate skipped=true run=" + run + " reason=" + refusal);
            return;
        }
        try
        {
            File.WriteAllText(marker, run.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception exception)
        {
            Log("regenerate marker_write_failed=true error=" + exception.Message);
        }
        Log(
            "regenerate done=true run="
                + run
                + " "
                + summary
                + " (restart the regular nodes once the World Authority has saved)"
        );
    }

    /// <summary>Null when the stations were placed again, else why not.</summary>
    internal static string Regenerate(out string summary)
    {
        summary = null;
        MySessionComponentEconomy economy =
            MySession.Static.GetComponent<MySessionComponentEconomy>();
        if (economy?.EconomyDefinition == null)
            return "no_economy_component";
        int planets = MyEntities.GetEntities().OfType<MyPlanet>().Count();
        if (planets == 0)
            return "no_planets_loaded";
        List<MyFaction> factions = MySession.Static.Factions.m_factions.Values.ToList();
        int built = factions.Sum(f => f.Stations.Count(s => s.StationEntityId != 0));
        if (built > 0)
            // Vanilla adds a full set per faction; a faction that keeps a built station would get one more set.
            return "stations_already_built count=" + built;
        int removed = 0;
        foreach (MyFaction faction in factions)
        {
            removed += faction.m_stations.Count;
            faction.m_stations.Clear();
        }
        new MyStationGenerator(economy.EconomyDefinition).GenerateStations(
            MySession.Static.Factions
        );
        economy.ForceEconomyTick();
        var placed = factions
            .SelectMany(f => f.Stations)
            .GroupBy(s => s.Type)
            .Select(g => g.Key + "=" + g.Count());
        summary =
            "planets=" + planets + " removed=" + removed + " placed=" + string.Join(",", placed);
        return null;
    }

    // ---- regular node: a station this node built ----

    /// <summary>Stations this node built that the World Authority's state does not show yet.</summary>
    private static List<(long Faction, long Station, long Grid, long SafeZone)> Unrecorded()
    {
        var result = new List<(long, long, long, long)>();
        foreach (MyFaction faction in MySession.Static.Factions.m_factions.Values)
        foreach (IMyFactionStation station in faction.Stations)
            if (
                station is MyFactionStation built
                && built.StationEntityId != 0
                && !m_recorded.Contains(built.Id)
                && MyEntities.EntityExists(built.StationEntityId)
            )
                result.Add(
                    (faction.FactionId, built.Id, built.StationEntityId, built.SafeZoneEntityId)
                );
        return result;
    }

    /// <summary>Stations the last applied snapshot showed as built.</summary>
    private static readonly HashSet<long> m_recorded = new HashSet<long>();

    private static void ReportBuilt()
    {
        foreach (var station in Unrecorded())
            GlobalStateChannel.SendRequest(
                Subsystem,
                string.Join(",", station.Faction, station.Station, station.Grid, station.SafeZone)
            );
    }

    /// <summary>
    /// Regular node, before a faction snapshot replaces the local state: a station the snapshot shows as not built
    /// keeps the grid this node built for it, which the World Authority has not recorded yet.
    /// </summary>
    internal static void KeepLocalBuilds(MyObjectBuilder_FactionCollection snapshot)
    {
        if (ClusterRuntime.IsWorldAuthority || MySession.Static?.Factions == null)
            return;
        var local = new Dictionary<long, MyFactionStation>();
        foreach (MyFaction faction in MySession.Static.Factions.m_factions.Values)
        foreach (IMyFactionStation station in faction.Stations)
            if (station is MyFactionStation s)
                local[s.Id] = s;
        m_recorded.Clear();
        foreach (MyObjectBuilder_Faction faction in snapshot?.Factions ?? new())
        foreach (MyObjectBuilder_Station station in faction.Stations ?? new())
        {
            if (station.StationEntityId != 0)
            {
                m_recorded.Add(station.Id);
                continue;
            }
            if (
                local.TryGetValue(station.Id, out MyFactionStation mine)
                && mine.StationEntityId != 0
                && MyEntities.EntityExists(mine.StationEntityId)
            )
            {
                station.StationEntityId = mine.StationEntityId;
                station.SafeZoneEntityId = mine.SafeZoneEntityId;
            }
        }
    }

    // ---- World Authority: record a node's build ----

    private static void RecordAtAuthority(string origin, string payload)
    {
        long[] parts = (payload ?? "")
            .Split(',')
            .Select(x =>
                long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v)
                    ? v
                    : 0
            )
            .ToArray();
        if (parts.Length != 4 || parts[2] == 0)
            return;
        if (
            MySession.Static?.Factions?.TryGetFactionById(parts[0]) is not MyFaction faction
            || faction.GetStationById(parts[1]) is not MyFactionStation station
        )
            return;
        if (station.StationEntityId != 0)
        {
            if (station.StationEntityId != parts[2])
                Log(
                    "build ignored=true station="
                        + station.Id
                        + " recorded="
                        + station.StationEntityId
                        + " reported="
                        + parts[2]
                        + " node="
                        + origin
                );
            return;
        }
        station.StationEntityId = parts[2];
        station.SafeZoneEntityId = parts[3];
        Log("build recorded=true station=" + station.Id + " grid=" + parts[2] + " node=" + origin);
    }

    // ---- regular node: the economy tick's refill ----

    private static void RefillLocal()
    {
        MySessionComponentEconomy economy =
            MySession.Static.GetComponent<MySessionComponentEconomy>();
        foreach (MyFaction faction in MySession.Static.Factions.m_factions.Values)
        foreach (IMyFactionStation station in faction.Stations)
        {
            if (
                station is not MyFactionStation built
                || built.StationEntityId == 0
                || !MyEntities.EntityExists(built.StationEntityId)
            )
                continue;
            try
            {
                economy?.AddStationGrid(built.StationEntityId);
                built.Update(faction);
            }
            catch (Exception exception)
            {
                Log("refill failed=true station=" + built.Id + " error=" + exception.Message);
            }
        }
    }

    private static void Log(string message) =>
        Console.WriteLine("[ClusterPlugin] economy stations " + message);
}
