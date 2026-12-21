using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Sandbox.Game.Replication;
using VRage;
using VRage.Network;
using VRage.Replication;

namespace ClusterPlugin;

public static class ReplicationNetworkIdPatch
{
    private sealed class ImportIds
    {
        public readonly string Type;
        public readonly Queue<uint> Ids;

        public ImportIds(string type, Queue<uint> ids)
        {
            Type = type;
            Ids = ids;
        }
    }

    private static readonly ConditionalWeakTable<
        MyReplicationServer,
        Dictionary<string, ImportIds>
    > Imports = new();

    // Network ids the import deliberately let go of, because the replicable they were captured
    // for no longer exists on the target (see Finalize). The client views transferred alongside
    // still name those ids: the adopt has to skip those entries rather than refuse the client,
    // which is what detached Reg04 on 2026-08-14 after this class stopped failing the import.
    private static readonly ConditionalWeakTable<MyReplicationServer, HashSet<uint>> DroppedIds =
        new();

    public static bool WasDropped(MyReplicationServer server, uint networkId) =>
        DroppedIds.GetOrCreateValue(server).Contains(networkId);

    public static void RequireComplete(MyReplicationServer server)
    {
        int count = Imports.GetOrCreateValue(server).Count;
        if (count != 0)
            throw new InvalidOperationException(
                "Transferred replicable hierarchy is incomplete: "
                    + count
                    + " identities unresolved"
            );
    }

    internal static void Reassign(MyReplicationServer server, IMyNetObject obj, uint explicitId)
    {
        NetworkId requested = new NetworkId(explicitId);
        using (server.m_networkObjectLock.AcquireExclusiveUsing())
        {
            if (
                server.m_objectToNetworkID.TryGetValue(obj, out NetworkId current)
                && current.Equals(requested)
            )
                return;
            // Names the holder so a recurrence explains itself (T-0143: it used to be an id this node reissued).
            if (
                server.m_networkIDToObject.TryGetValue(requested, out IMyNetObject existing)
                && existing != obj
            )
                throw new InvalidOperationException(
                    "NetworkId "
                        + requested
                        + " belongs to a different replicated object: "
                        + existing.GetType().Name
                        + (existing is IMyEntityReplicable entity ? "/" + entity.EntityId : "")
                        + (
                            existing is IMyReplicable replicable
                                ? " valid=" + replicable.IsValid
                                : ""
                        )
                );
            if (server.m_objectToNetworkID.TryGetValue(obj, out NetworkId oldId))
                server.m_networkIDToObject.Remove(oldId);
            server.m_objectToNetworkID[obj] = requested;
            server.m_networkIDToObject[requested] = obj;
        }
    }

    // T-0142. An event-proxy component replicable can outlive its component's attachment: the
    // component leaves its container (Instance.Entity becomes null) while the replicable stays in
    // the server's tree. Its GetParent() is MyExternalReplicable.FindByObject(Instance.Entity), a
    // dictionary lookup, so it throws ArgumentNullException('key') - and because the object never
    // leaves the tree, EVERY later walk on that node threw with it: on w31 (2026-09-13) six node
    // lifetimes across node-1/3/4 went from their first failure to their restart with 311 failed
    // prepare-imports and not one success.
    // Such a replicable has no identity to transfer and nothing to receive; skip it and its subtree.
    private static readonly ConditionalWeakTable<IMyReplicable, object> ReportedDetached = new();
    private static readonly object Reported = new object();

    internal static bool IsDetachedProxy(IMyReplicable replicable) =>
        replicable is MyEventProxyEntityComponentReplicable proxy && proxy.Instance?.Entity == null;

    /// <summary>GetParent() that answers null for a detached replicable instead of throwing.</summary>
    internal static IMyReplicable ParentOf(MyReplicationServer server, IMyReplicable replicable) =>
        IsDetached(server, replicable) ? null : replicable.GetParent();

    internal static bool IsDetached(MyReplicationServer server, IMyReplicable replicable)
    {
        if (!IsDetachedProxy(replicable))
            return false;
        MyEventProxyEntityComponentReplicable proxy =
            (MyEventProxyEntityComponentReplicable)replicable;
        if (!ReportedDetached.TryGetValue(replicable, out _))
        {
            ReportedDetached.AddOrUpdate(replicable, Reported);
            // Once per object: which component, and whether the replication layer still has it
            // registered, name the vanilla path that left it behind.
            NetworkId id = server.GetNetworkIdByObject(replicable);
            Console.WriteLine(
                "[ClusterPlugin] detached replicable skipped: type="
                    + replicable.GetType().Name
                    + " component="
                    + (proxy.Instance?.GetType().FullName ?? "null")
                    + " networkId="
                    + (
                        id.IsInvalid
                            ? "unregistered"
                            : id.Value.ToString(CultureInfo.InvariantCulture)
                    )
                    + " valid="
                    + replicable.IsValid
                    + " children="
                    + server.m_replicables.GetChildren(replicable).Count
            );
        }
        return true;
    }

    private static string Identity(
        MyReplicationServer server,
        IMyReplicable replicable,
        bool failIfRootHasNoEntity
    )
    {
        List<IMyReplicable> path = new List<IMyReplicable>();
        IMyReplicable current = replicable;
        while (true)
        {
            if (IsDetached(server, current))
                return null;
            IMyReplicable parent = current.GetParent();
            if (parent == null)
                break;
            path.Add(current);
            current = parent;
        }
        if (current is not IMyEntityReplicable root)
        {
            if (failIfRootHasNoEntity)
                throw new InvalidOperationException(
                    "Transferred replicable root has no EntityId: " + current.GetType().FullName
                );
            return null;
        }
        StringBuilder identity = new StringBuilder(
            root.EntityId.ToString(CultureInfo.InvariantCulture)
        );
        for (int i = path.Count - 1; i >= 0; i--)
        {
            IMyReplicable child = path[i];
            identity
                .Append('/')
                .Append(
                    Convert.ToBase64String(
                        Encoding.UTF8.GetBytes(child.GetType().AssemblyQualifiedName)
                    )
                )
                .Append('.')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(StableChildIdentity(child))));
        }
        return identity.ToString();
    }

    internal static string StableChildIdentity(IMyReplicable replicable)
    {
        // SE-1083: an entity under another replicable is a character seated in a block of a grid, and its InstanceName
        // is MyCharacter.ToString(), the character model. Two seated "Default_Astronaut"s on one station grid had one
        // identity, the export kept only the first one's ids, and the target minted new ones for the other, so that
        // client's adopt-ready failed "binding does not match source" until the readiness budget ran out (trader bots
        // in the lounge seats of North Station, octahedron-test 2026-11-05). The EntityId goes over unchanged.
        if (replicable is IMyEntityReplicable entity)
            return entity.EntityId.ToString(CultureInfo.InvariantCulture);
        string typeName = replicable.GetType().FullName;
        if (typeName == "Sandbox.Game.Replication.MyEventProxyEntityComponentReplicable")
        {
            // A block can carry several components of the SAME type, each with its own event
            // proxy: a Prototech Gyroscope holds three MyRotatingSubpartComponent instances,
            // one per rotating subpart. Their InstanceName is just the component type name,
            // so all of them collapsed to one identity and the export silently dropped all
            // but the first from the transferred network state - the client-view adopt then
            // aborted on the unmapped ids (KI-3, 2026-08-12 06:45). The component's own
            // subtype tells the instances apart; append it when there is one.
            string subtype = SubtypeOf(InstanceOf(replicable));
            string baseName = replicable.InstanceName ?? string.Empty;
            return subtype == null ? baseName : baseName + ":" + subtype;
        }
        if (typeName != "Sandbox.Game.Replication.MyInventoryReplicable")
            return replicable.InstanceName ?? string.Empty;
        object inventory = InstanceOf(replicable);
        object owner = inventory?.GetType().GetProperty("Owner")?.GetValue(inventory);
        if (owner == null)
            return replicable.InstanceName ?? string.Empty;
        object entityId = owner.GetType().GetProperty("EntityId")?.GetValue(owner);
        object inventoryIndex = inventory
            .GetType()
            .GetProperty("InventoryIdx")
            ?.GetValue(inventory);
        if (entityId != null && inventoryIndex != null)
            return entityId + ":" + inventoryIndex;
        return replicable.InstanceName ?? string.Empty;
    }

    private static object InstanceOf(IMyReplicable replicable)
    {
        for (Type type = replicable.GetType(); type != null; type = type.BaseType)
        {
            PropertyInfo instanceProperty = type.GetProperty(
                "Instance",
                BindingFlags.Instance
                    | BindingFlags.Public
                    | BindingFlags.NonPublic
                    | BindingFlags.DeclaredOnly
            );
            if (instanceProperty != null)
                return instanceProperty.GetValue(replicable);
        }
        return null;
    }

    private static string SubtypeOf(object component)
    {
        if (component == null)
            return null;
        Type type = component.GetType();
        object value =
            type.GetProperty("SubtypeId", BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(component)
            ?? (object)
                type.GetField("SubtypeId", BindingFlags.Instance | BindingFlags.Public)
                    ?.GetValue(component)
            ?? type.GetProperty("SubtypeName", BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(component);
        string subtype = value?.ToString();
        return string.IsNullOrEmpty(subtype) ? null : subtype;
    }
}
