using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace ClusterPlugin;

/// <summary>
/// SE-2851: the node's side of unit ownership (Docs/GhostGrids.md, "Unit ownership"). It holds a
/// <see cref="UnitNodeState"/> per unit this node has heard of, reports them on the liveness heartbeat and applies the
/// Registry's answer: a grant taken starts the shadow stream to its target, a decision that ends it stops the stream,
/// and a shadow whose grant ended is downgraded to a plain ghost.
/// </summary>
internal static class UnitService
{
    private static readonly Dictionary<long, UnitNodeState> States = new();
    private static readonly object Lock = new();

    private static string Self => Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? "node";

    private static UnitNodeState Get(long unit)
    {
        if (!States.TryGetValue(unit, out UnitNodeState state))
            States[unit] = state = new UnitNodeState(unit);
        return state;
    }

    /// <summary>Game thread: a shadow state of <paramref name="grant"/> arrived; true when this node may hold it.</summary>
    internal static bool OnShadowState(long unit, long grant, long stamp, long held)
    {
        lock (Lock)
            return Get(unit).OnDelta(grant, stamp, held);
    }

    /// <summary>The role this node has in <paramref name="unit"/>, <see cref="UnitNodeState.Ghost"/> when it has none.</summary>
    internal static string RoleOf(long unit)
    {
        lock (Lock)
            return States.TryGetValue(unit, out UnitNodeState state)
                ? state.Role
                : UnitNodeState.Ghost;
    }

    /// <summary>The units this node simulates (role sim), with their epochs.</summary>
    internal static List<(long Unit, long Epoch)> Owned()
    {
        lock (Lock)
            return States
                .Values.Where(state => state.Role == UnitNodeState.Sim)
                .Select(state => (state.Unit, state.Epoch))
                .ToList();
    }

    /// <summary>The heartbeat's Units field (the Registry's UnitReport), or null with nothing to report.</summary>
    internal static object[] Reports()
    {
        lock (Lock)
        {
            List<object> reports = new();
            foreach (UnitNodeState state in States.Values)
                if (state.Report() is { } report)
                    reports.Add(
                        new
                        {
                            state.Unit,
                            report.Role,
                            report.Epoch,
                            report.Handled,
                            report.Query,
                            report.Abandoned,
                            Answer = report.Answer is { } answer
                                ? new
                                {
                                    answer.Grant,
                                    answer.Started,
                                    answer.Shadow,
                                }
                                : null,
                        }
                    );
            return reports.Count == 0 ? null : reports.ToArray();
        }
    }

    /// <summary>Heartbeat thread: the heartbeat answer's Units, the Registry's messages for this node (none when it is
    /// not an array).</summary>
    internal static void OnMessages(JsonElement units)
    {
        List<(long Unit, string Type, long Epoch, string Node)> messages = new();
        if (units.ValueKind == JsonValueKind.Array)
            foreach (JsonElement message in units.EnumerateArray())
                messages.Add(
                    (
                        Prop(message, "Unit").GetInt64(),
                        Prop(message, "Type").GetString(),
                        Prop(message, "Epoch").GetInt64(),
                        Prop(message, "Node").GetString()
                    )
                );
        Apply(messages);
    }

    /// <summary>Applies the Registry's messages, then brings the shadow stream and the shadow in line with each state.</summary>
    internal static void Apply(
        IEnumerable<(long Unit, string Type, long Epoch, string Node)> messages
    )
    {
        lock (Lock)
        {
            HashSet<long> heard = new();
            foreach (
                IGrouping<
                    long,
                    (long Unit, string Type, long Epoch, string Node)
                > unit in messages.GroupBy(m => m.Unit)
            )
            {
                UnitNodeState state = Get(unit.Key);
                heard.Add(unit.Key);
                state.Apply(
                    unit.Select(m => (m.Type, m.Epoch, m.Node)),
                    Self,
                    mayDrop: state.Role != UnitNodeState.Stopped
                );
            }
            // A unit the Registry sent nothing for ends its repeated probe answer.
            foreach (UnitNodeState state in States.Values)
                if (!heard.Contains(state.Unit))
                    state.Apply(Array.Empty<(string, long, string)>(), Self, true);
            foreach (UnitNodeState state in States.Values)
                Reconcile(state);
        }
    }

    private static void Reconcile(UnitNodeState state)
    {
        if (state.Role == UnitNodeState.Sim && state.FlipGrant > 0)
            GhostGrids.StartShadow(state.Unit, state.FlipGrant, state.FlipTarget);
        else if (GhostGrids.Streaming(state.Unit))
            GhostGrids.StopShadow(state.Unit);
        if (state.Role != UnitNodeState.Shadow)
        {
            long unit = state.Unit;
            GhostGrids.Post(() => GhostGrids.DowngradeUnit(unit));
        }
    }

    internal static object Status()
    {
        lock (Lock)
            return States
                .Values.Select(state => new
                {
                    unit = state.Unit,
                    role = state.Role,
                    epoch = state.Epoch,
                    seen = state.Seen,
                    refused = state.Refused,
                    handled = state.Handled,
                    flipGrant = state.FlipGrant,
                    flipTarget = state.FlipTarget,
                })
                .ToArray();
    }

    private static JsonElement Prop(JsonElement element, string name)
    {
        foreach (JsonProperty property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        throw new KeyNotFoundException(name);
    }
}
