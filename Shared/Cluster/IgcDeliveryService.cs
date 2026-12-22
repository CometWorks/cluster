using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.GameSystems.IntergridCommunication;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI.Ingame;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// WA-4: cross-node IGC delivery.
/// <para>
/// Vanilla resolves an addressee with <c>MyIGCSystemSessionComponent.GetContextForPB</c>, which only sees blocks
/// loaded on the calling node, and drops a broadcast that has no local listener. Both are correct on one server
/// and wrong in a cluster: a programmable block on another node is indistinguishable from one that does not
/// exist. <see cref="IgcEndpointRegistryService"/> already answers "where does this address live"; this service
/// carries the message there.
/// </para>
/// <para>
/// Reachability is decided on the sending node, where the source block, its grid and the proxy antennas of remote
/// grids all exist. The receiving node therefore delivers what it is given without re-evaluating the antenna
/// graph - it could not, since the sender's block is not loaded there.
/// </para>
/// </summary>
public static class IgcDeliveryService
{
    private const string Subsystem = "igc-listeners";
    private static readonly object Sync = new object();
    private static readonly HttpClient Transport = ClusterHttp.Client(TimeSpan.FromSeconds(10));
    private static readonly Dictionary<Guid, ClusterIgcDeliveryResult> Delivered = new();
    private static readonly Queue<Guid> DeliveredOrder = new();
    private static readonly Dictionary<string, long> ReceivedSequence = new(StringComparer.Ordinal);
    private static readonly Dictionary<
        string,
        SortedDictionary<long, ClusterIgcDelivery>
    > Buffered = new(StringComparer.Ordinal);
    private static readonly Dictionary<long, Hold> Holds = new();
    private static readonly List<ScopedRetry> ScopedRetries = new();
    private const int ScopedRetryWindowMilliseconds = 30000;
    private static readonly Dictionary<string, ClusterIgcListeners> Reports = new(
        StringComparer.Ordinal
    );
    private static readonly Dictionary<string, long> Sequences = new(StringComparer.Ordinal);
    private static readonly List<object> Journal = new();
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;
    private static ClusterIgcListeners[] m_listeners = Array.Empty<ClusterIgcListeners>();
    private static string m_snapshot = IgcDeliveryCodec.WriteListeners(
        Array.Empty<ClusterIgcListeners>()
    );
    private static double m_nextReport;
    private static long m_sequence;

    private const int MaxDeliveredKeys = 4096;
    private const int MaxBufferedPerSender = 64;
    private const int MaxJournal = 128;
    private const int MaxHeldPerBlock = 256;
    private const int ForwardWindowMilliseconds = 30000;

    // Waiting for the delivery on the calling thread would stop a script's run until the receiving node's game thread
    // answers. Two nodes sending to each other at once would each wait for the other until the HTTP timeout, game threads
    // included. So deliveries go out in the background, one request at a time per node: the receiver takes the first
    // number it sees from a stream as the stream's base, so they have to arrive in order. A request carries all that
    // waits, as the receiver takes one request per frame.
    private const int MaxOutboxPerTarget = 1024;
    private const int MaxRequestPayload = 1024 * 1024;
    private static readonly Dictionary<string, Queue<ClusterIgcDelivery>> Outbox = new(
        StringComparer.Ordinal
    );
    private static readonly HashSet<string> Sending = new(StringComparer.Ordinal);

    internal static void Install()
    {
        ClusterRuntime.AuthorizeRegistryClient(Transport);
        GlobalStateChannel.RegisterAuthorityHandler(Subsystem, ReceiveReport);
        GlobalStateChannel.RegisterReplicaHandler(Subsystem, ApplySnapshot);
        GlobalStateChannel.RegisterSnapshot(Subsystem, Snapshot, ApplySnapshot);
        MyIntergridCommunicationContextPatch.Install();
    }

    /// <summary>
    /// Sends a unicast whose addressee is not loaded here. Returns false for an address the cluster has never seen
    /// - which is exactly vanilla's answer for a non-existent addressee - and for a payload shape that cannot
    /// cross a node boundary.
    /// </summary>
    public static bool SendRemoteUnicast(
        MyProgrammableBlock source,
        long addressee,
        string tag,
        object data
    )
    {
        if (!ClusterRuntime.IsClustered || source == null || string.IsNullOrEmpty(tag))
            return false;
        if (!IgcEndpointRegistryService.TryGetEndpoint(addressee, out ClusterIgcEndpoint endpoint))
            return false;
        // This node takes the message itself, without a context for the address: it holds the block's unit stopped,
        // or the unit just started here and the endpoint directory still names its old owner (SE-2963).
        bool held;
        lock (Sync)
            held =
                Holds.TryGetValue(addressee, out Hold hold)
                && (
                    hold.Arrived
                        ? hold.UsesIgc || hold.AwaitsAt(ClusterRuntime.LocalMilliseconds)
                        : endpoint.Origin == Node
                );
        if (endpoint.Origin == Node && !held)
            return false;
        if (!IsReachable(source, endpoint))
            return false;
        if (!IgcDeliveryCodec.TryEncode(data, out string type, out string payload))
            return false;
        ClusterIgcDelivery delivery = NewDelivery(
            source,
            addressee,
            tag,
            type,
            payload,
            distance: 0,
            endpoint.Origin
        );
        return held ? HoldLocal(delivery) : Send(endpoint.Origin, delivery);
    }

    /// <summary>
    /// Fans a broadcast out to the other nodes that currently have a listener for the tag. Vanilla drops a
    /// broadcast nobody listens for, so the listener registry keeps a script's heartbeat from becoming
    /// cluster-wide traffic.
    /// </summary>
    public static void SendRemoteBroadcast(
        MyProgrammableBlock source,
        string tag,
        object data,
        int distance
    )
    {
        if (!ClusterRuntime.IsClustered || source == null || string.IsNullOrEmpty(tag))
            return;
        string[] targets;
        lock (Sync)
            targets = m_listeners
                .Where(node =>
                    node.Origin != Node && node.Tags.Contains(tag, StringComparer.Ordinal)
                )
                .Select(node => node.Origin)
                .ToArray();
        if (targets.Length == 0)
            return;
        if (!IgcDeliveryCodec.TryEncode(data, out string type, out string payload))
            return;
        foreach (string target in targets)
        {
            // A separate operation id per target: each node records its own exactly-once delivery.
            Send(target, NewDelivery(source, 0, tag, type, payload, distance, target));
        }
    }

    /// <summary>
    /// Accepts a delivery on the addressee's node. Exactly-once by operation id, and in per-sender sequence order:
    /// a handover can retry a send or reorder two in flight, and a script that reads a stream of positions must
    /// not see them jump backwards. Out-of-order arrivals are held until the gap closes or the buffer is full.
    /// </summary>
    public static ClusterIgcDeliveryResult Deliver(ClusterIgcDelivery delivery)
    {
        IgcDeliveryCodec.Validate(delivery);
        lock (Sync)
            if (Delivered.TryGetValue(delivery.OperationId, out ClusterIgcDeliveryResult replay))
                return replay;
        // The target node is part of the stream identity: sender-side sequences are numbered per target node, so
        // after a handover the forwarded old stream and the fresh stream against the new owner must not share
        // reorder state - the fresh stream restarts at 1 and would otherwise read as duplicate sequences.
        string sender =
            delivery.Origin
            + "/"
            + delivery.SourceAddress
            + "/"
            + (delivery.TargetNode ?? string.Empty);
        var ready = new List<ClusterIgcDelivery>();
        lock (Sync)
        {
            ReceivedSequence.TryGetValue(sender, out long last);
            // The first message from a sender establishes the base; there is no gap to wait for.
            if (last == 0)
                last = delivery.Sequence - 1;
            if (delivery.Sequence <= last)
                return Record(
                    delivery.OperationId,
                    new ClusterIgcDeliveryResult(false, "duplicate sequence")
                );
            SortedDictionary<long, ClusterIgcDelivery> pending = Buffered.TryGetValue(
                sender,
                out var existing
            )
                ? existing
                : Buffered[sender] = new SortedDictionary<long, ClusterIgcDelivery>();
            pending[delivery.Sequence] = delivery;
            while (pending.Count > 0)
            {
                long next = pending.Keys.First();
                // Release contiguously, or force the oldest through once the buffer is full: past that bound the
                // gap is a lost message, and stalling the sender forever is worse than delivering what arrived.
                if (next != last + 1 && pending.Count <= MaxBufferedPerSender)
                    break;
                ready.Add(pending[next]);
                pending.Remove(next);
                last = next;
            }
            ReceivedSequence[sender] = last;
            if (pending.Count == 0)
                Buffered.Remove(sender);
        }
        ClusterIgcDeliveryResult result = new ClusterIgcDeliveryResult(
            false,
            "buffered out of order"
        );
        foreach (ClusterIgcDelivery item in ready)
        {
            ClusterIgcDeliveryResult applied = Route(item);
            if (item.OperationId == delivery.OperationId)
                result = applied;
            else
                Record(item.OperationId, applied);
        }
        return Record(delivery.OperationId, result);
    }

    /// <summary>
    /// SE-2963: what waits for a programmable block whose unit is in a flip. The owner stops the unit at T and the
    /// target starts it on the end marker, or the flip is given back. In between no node runs the block's script, and
    /// a message enqueued on the stopped copy is never read. The stopped owner holds such messages, in order, and when
    /// the unit runs again sends them to its new owner or delivers them here. The new owner delivers them ahead of
    /// what was sent since it started the unit.
    /// </summary>
    private sealed class Hold
    {
        /// <summary>What the node that stopped the unit took for the block, on that node or sent on to this one.</summary>
        public readonly List<ClusterIgcDelivery> Queue = new();

        /// <summary>On the unit's new owner: what was sent to the block since the unit started here. It follows the
        /// queue once the old owner said it has sent all it held (<see cref="Awaiting"/>).</summary>
        public readonly List<ClusterIgcDelivery> Fresh = new();
        public long Unit;

        /// <summary>The IGC context the block had when its unit stopped. The stopped copy keeps it, so the game
        /// still finds the block's listeners, and what it would enqueue on them waits here instead
        /// (<see cref="HoldEnqueue"/>). Null once the unit runs again.</summary>
        public MyIntergridCommunicationContext Stopped;

        /// <summary>The node that started the unit. Null while it is stopped, when it runs on here, and when
        /// another node owns it by the Registry's decision: the endpoint directory names that one.</summary>
        public string Target;

        /// <summary>0 while the unit is stopped here. Afterwards the time this entry goes: until then a unicast
        /// from a node whose endpoint directory still names this node follows the unit.</summary>
        public double Deadline;

        /// <summary>The unit arrives here: what waits is for the block on this node, once its script is made
        /// again.</summary>
        public bool Arrived;

        /// <summary>On the unit's new owner: until this time, or the old owner's word that it sent all it held,
        /// new messages wait in <see cref="Fresh"/>. 0 otherwise.</summary>
        public double Awaiting;

        /// <summary>The block had IGC open when its unit stopped, so a held message makes its context again
        /// (<see cref="Apply"/>). Vanilla: a block that never opened IGC receives nothing.</summary>
        public bool UsesIgc;

        /// <summary>Messages <see cref="HoldEnqueue"/> could not keep since the unit stopped.</summary>
        public int Discarded;

        public bool AwaitsAt(double now) => now < Awaiting;
    }

    private const string HeldNote = "held for the block's unit";

    // The old owner's word to the new one that it sent everything it held for a unit, with the blocks it held
    // for: a broadcast no script listens for, queued behind the held deliveries on the same link. A node that does not
    // know it finds no listener.
    private const string ReleasedTag = "\0cluster/unit-released";

    // How long the new owner waits for that word. An old owner that never says it (a build before SE-2963, a lost
    // answer to the end marker) delays the block's new messages by this much, once.
    private const int AwaitReleaseMilliseconds = 3000;

    // The service's own delivery of a held message, which HoldEnqueue lets through. Game thread.
    private static bool m_delivering;

    // Messages HoldEnqueue could not keep: past the bound of a block, or of a shape that cannot cross to another node.
    private static long m_heldDiscarded;

    /// <summary>
    /// Game thread, at T, before the unit's grids turn into ghosts or close (<see cref="GhostGrids"/> StopUnitNow):
    /// from now on this node holds what arrives for the unit's programmable blocks that use IGC.
    /// </summary>
    internal static void UnitStopped(long unit, IEnumerable<MyCubeGrid> grids)
    {
        MyIGCSystemSessionComponent system = MyIGCSystemSessionComponent.Static;
        if (system == null)
            return;
        foreach (
            MyProgrammableBlock block in grids
                .SelectMany(grid => grid.GetFatBlocks<MyProgrammableBlock>())
                .ToArray()
        )
        {
            MyIntergridCommunicationContext context = system.GetContextForPB(block.EntityId);
            lock (Sync)
            {
                if (!Holds.TryGetValue(block.EntityId, out Hold hold))
                {
                    // Vanilla: a block that never opened IGC receives nothing.
                    if (context == null)
                        continue;
                    hold = Holds[block.EntityId] = new Hold();
                }
                // What still waited for the block here goes with the unit, in its order.
                hold.Queue.AddRange(hold.Fresh);
                hold.Fresh.Clear();
                hold.Unit = unit;
                hold.Stopped = context;
                hold.Target = null;
                hold.Deadline = 0;
                hold.Arrived = false;
                hold.Awaiting = 0;
                hold.UsesIgc = true;
                hold.Discarded = 0;
            }
            if (context == null)
                continue;
            // What the script had not read yet goes with the unit too.
            Drain(context.UnicastListener);
            foreach (
                BroadcastListener listener in (
                    context.m_broadcastListeners ?? new HashSet<BroadcastListener>()
                ).ToArray()
            )
                Drain(listener);
        }
    }

    private static void Drain(MyMessageListener listener)
    {
        while (listener.HasPendingMessage)
            HoldEnqueue(listener, listener.AcceptMessage());
    }

    /// <summary>
    /// Game thread, from the prefix of <c>MyMessageListener.EnqueueMessage</c>: true when the message was taken to wait
    /// for the listener's unit. Every way into a listener passes here: the game's own dispatch from a block on this
    /// node, after its reach check, and a delivery from another node. A listener of a stopped unit takes nothing. One
    /// of a unit that just started here takes new messages only after the ones its old owner held.
    /// </summary>
    internal static bool HoldEnqueue(MyMessageListener listener, MyIGCMessage message)
    {
        lock (Sync)
        {
            if (
                Holds.Count == 0
                || m_delivering
                || listener.Context?.ProgrammableBlock is not { } block
                || !Holds.TryGetValue(block.EntityId, out Hold hold)
            )
                return false;
            bool stopped = hold.Stopped == listener.Context;
            if (!stopped && !Waits(hold))
                return false;
            List<ClusterIgcDelivery> queue = stopped ? hold.Queue : hold.Fresh;
            bool broadcast = listener is BroadcastListener;
            string type = null,
                payload = null;
            string error =
                queue.Count >= MaxHeldPerBlock ? "hold buffer full"
                : string.IsNullOrEmpty(message.Tag) ? "a message without a tag cannot be held"
                : !IgcDeliveryCodec.TryEncode(message.Data, out type, out payload)
                    ? "data of this type cannot be held"
                : null;
            ClusterIgcDelivery delivery = new ClusterIgcDelivery(
                Guid.NewGuid(),
                Node,
                message.Source,
                broadcast ? 0 : block.EntityId,
                message.Tag,
                type,
                payload,
                (int)TransmissionDistance.AntennaRelay,
                0,
                Node,
                // The original broadcast reached every other listener: this copy is for the one block.
                broadcast ? block.EntityId : 0
            );
            if (error == null)
            {
                queue.Add(delivery);
                return true;
            }
            // The message is discarded, as a listener drops what exceeds its own bound. The counter has every one, the
            // journal and the log the first of each stop.
            m_heldDiscarded++;
            if (hold.Discarded++ == 0)
            {
                RecordJournal(delivery, Node, false, error);
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] igc: a message for programmable block "
                        + block.EntityId
                        + " of stopped unit "
                        + hold.Unit
                        + " is discarded, "
                        + error
                        + "; the status counts the rest (heldDiscarded)"
                );
            }
            return true;
        }
    }

    /// <summary>On the unit's new owner: a new message for the block has to wait behind others.</summary>
    private static bool Waits(Hold hold) =>
        hold.Arrived
        && (
            hold.AwaitsAt(ClusterRuntime.LocalMilliseconds)
            || hold.Queue.Count > 0
            || hold.Fresh.Count > 0
        );

    /// <summary>
    /// Game thread: the stopped unit runs again. <paramref name="target"/> is the node that started it; null when it
    /// runs on here (the flip was given back) or the Registry gave it to a node the endpoint directory will name.
    /// The stopped copies' contexts go, so a unicast of a block on this node takes the cross-node path from here on,
    /// as it does on every other node. Called once per stop.
    /// </summary>
    internal static void UnitReleased(long unit, string target)
    {
        KeyValuePair<long, Hold>[] released;
        lock (Sync)
            released = Holds
                .Where(pair => pair.Value.Unit == unit && pair.Value.Deadline == 0)
                .ToArray();
        MyIGCSystemSessionComponent system = MyIGCSystemSessionComponent.Static;
        foreach ((long block, Hold hold) in released)
        {
            MyIntergridCommunicationContext stopped = hold.Stopped;
            if (stopped is { IsActive: true } && system?.GetContextForPB(block) == stopped)
            {
                // What was sent in the last frame is dispatched in the next one, to a context that is gone by then.
                foreach (MyIGCSystemSessionComponent.Message sent in system.m_messagesForNextTick)
                {
                    if (!sent.Source.IsActive || sent.Source == stopped)
                        continue;
                    MyIGCMessage message = new MyIGCMessage(
                        sent.Data,
                        sent.Tag,
                        sent.Source.GetAddressOfThisContext()
                    );
                    if (sent.UnicastDestination == stopped)
                        HoldEnqueue(stopped.UnicastListener, message);
                    // A broadcast, by the game's own dispatch rule.
                    else if (
                        !sent.IsUnicast
                        && stopped.m_broadcastListeners != null
                        && sent.Source.IsConnectedTo(stopped, sent.TransmissionDistance)
                    )
                        foreach (BroadcastListener listener in stopped.m_broadcastListeners)
                            if (listener.IsActive && listener.Tag == sent.Tag)
                                HoldEnqueue(listener, message);
                }
                system.EvictContextFor(stopped.ProgrammableBlock);
            }
            lock (Sync)
            {
                hold.Stopped = null;
                hold.Target = target;
                hold.Deadline = ClusterRuntime.LocalMilliseconds + ForwardWindowMilliseconds;
            }
        }
        if (target == null || !ClusterRuntime.IsClustered)
            return;
        // The new owner holds back what is sent to the unit's blocks until it has everything this node held.
        PumpHolds();
        Send(
            target,
            new ClusterIgcDelivery(
                Guid.NewGuid(),
                Node,
                unit,
                0,
                ReleasedTag,
                "string",
                string.Join(",", released.Select(pair => pair.Key)),
                (int)TransmissionDistance.AntennaRelay,
                0,
                target
            )
        );
    }

    /// <summary>
    /// Game thread: a flip's target started the unit from its shadow (<see cref="GhostGrids"/> StartFromShadow). What
    /// is sent to its programmable blocks from now on waits until the old owner's held messages are here, so a script
    /// reads them in the order they were sent.
    /// </summary>
    internal static void UnitArriving(long unit, IEnumerable<long> blocks)
    {
        double now = ClusterRuntime.LocalMilliseconds;
        lock (Sync)
            foreach (long block in blocks)
            {
                if (!Holds.TryGetValue(block, out Hold hold))
                    hold = Holds[block] = new Hold();
                hold.Unit = unit;
                hold.Stopped = null;
                hold.Target = null;
                hold.Arrived = true;
                hold.Deadline = now + ForwardWindowMilliseconds;
                hold.Awaiting = now + AwaitReleaseMilliseconds;
            }
    }

    /// <summary>Any thread: a unicast of a block on this node to a block this node holds messages for waits with the
    /// ones that crossed a node boundary.</summary>
    private static bool HoldLocal(ClusterIgcDelivery delivery)
    {
        lock (Sync)
        {
            if (!Holds.TryGetValue(delivery.Addressee, out Hold hold))
                return false;
            List<ClusterIgcDelivery> queue = hold.Arrived ? hold.Fresh : hold.Queue;
            if (queue.Count >= MaxHeldPerBlock)
                return false;
            queue.Add(delivery);
            return true;
        }
    }

    /// <summary>
    /// Game thread: applies a delivery, or holds it while the block it is for is in a flip. A unicast is anchored to
    /// its addressee and a scoped broadcast copy to its one listener block. A broadcast finds its listeners itself,
    /// and the ones of a unit in a flip hold their copy (<see cref="HoldEnqueue"/>).
    /// </summary>
    private static ClusterIgcDeliveryResult Route(ClusterIgcDelivery delivery)
    {
        long block = delivery.Addressee != 0 ? delivery.Addressee : delivery.ListenerScope;
        if (block == 0 && delivery.Tag == ReleasedTag)
        {
            HashSet<string> held = delivery.Payload.Split(',').ToHashSet();
            lock (Sync)
                foreach ((long id, Hold hold) in Holds)
                    if (hold.Unit == delivery.SourceAddress && hold.Arrived)
                    {
                        hold.Awaiting = 0;
                        hold.UsesIgc |= held.Contains(id.ToString(CultureInfo.InvariantCulture));
                    }
            return new ClusterIgcDeliveryResult(true, null);
        }
        if (block == 0)
            return Apply(delivery, moved: false);
        // Numbered for another node: the node that stopped the block's unit sent it on.
        bool forwarded = delivery.TargetNode != null && delivery.TargetNode != Node;
        bool ready = Ready(block);
        double deadline = ClusterRuntime.LocalMilliseconds + ForwardWindowMilliseconds;
        lock (Sync)
        {
            Holds.TryGetValue(block, out Hold hold);
            if (hold == null && forwarded && !ready)
                hold = Holds[block] = new Hold { Arrived = true, Deadline = deadline };
            // The node this entry sends to sent the delivery here: the unit is on its way back.
            else if (hold != null && forwarded && hold.Target == delivery.TargetNode)
            {
                hold.Target = null;
                hold.Arrived = true;
                hold.Deadline = deadline;
            }
            if (hold != null)
            {
                hold.UsesIgc |= forwarded;
                // Behind what already waits, so the order holds. On the unit's new owner the old owner's
                // deliveries go first.
                List<ClusterIgcDelivery> queue =
                    forwarded || !hold.Arrived
                        ? hold.Deadline == 0 || hold.Queue.Count > 0 || !ready
                            ? hold.Queue
                            : null
                        : Waits(hold) || !ready
                            ? hold.Fresh
                            : null;
                if (queue != null)
                {
                    // Refuse rather than evict past the bound: dropping the oldest would punch a hole into an
                    // ordered stream, while the sender's journal shows this refusal.
                    if (queue.Count >= MaxHeldPerBlock)
                        return new ClusterIgcDeliveryResult(false, "hold buffer full");
                    queue.Add(delivery);
                    return new ClusterIgcDeliveryResult(true, HeldNote);
                }
            }
        }
        return Deliver(delivery, forwarded);
    }

    /// <summary>Game thread: the service's own delivery to a block it holds messages for.</summary>
    private static ClusterIgcDeliveryResult Deliver(ClusterIgcDelivery delivery, bool moved)
    {
        m_delivering = true;
        try
        {
            return Apply(delivery, moved);
        }
        finally
        {
            m_delivering = false;
        }
    }

    /// <summary>
    /// The block is simulated here and its script, if it has one, is made. A context created before that is evicted
    /// by <c>MyProgrammableBlock.CreateInstance</c> with the messages in it.
    /// </summary>
    private static bool Ready(long block) =>
        MyEntities.TryGetEntityById(block, out MyEntity entity)
        && entity is MyProgrammableBlock { MarkedForClose: false } programmable
        && !GhostGrids.IsGhost(programmable)
        && !programmable.m_needsInstantiation;

    /// <summary>
    /// Game thread, every frame: what waited for a unit that runs again goes to it. Delivered here when the block is
    /// simulated here, else sent to the node that started the unit, or that the endpoint directory names once this
    /// node no longer answers for the block. A sent delivery names this node as its first target, so the receiver
    /// orders it in a stream of its own, and is forgotten here, so it is taken again if the unit comes back.
    /// </summary>
    private static void PumpHolds()
    {
        KeyValuePair<long, Hold>[] released;
        lock (Sync)
        {
            if (Holds.Count == 0)
                return;
            released = Holds.Where(pair => pair.Value.Deadline != 0).ToArray();
        }
        double now = ClusterRuntime.LocalMilliseconds;
        foreach ((long block, Hold hold) in released)
        {
            bool here = Ready(block);
            string target =
                here || hold.Arrived
                    ? null
                    : hold.Target
                        ?? (
                            IgcEndpointRegistryService.TryGetEndpoint(
                                block,
                                out ClusterIgcEndpoint endpoint
                            )
                            && endpoint.Origin != Node
                                ? endpoint.Origin
                                : null
                        );
            bool expired = now > hold.Deadline;
            ClusterIgcDelivery[] queue,
                fresh = Array.Empty<ClusterIgcDelivery>();
            lock (Sync)
            {
                if (!here && target == null && !expired)
                    continue;
                queue = hold.Queue.ToArray();
                hold.Queue.Clear();
                if (expired || target != null || !hold.AwaitsAt(now))
                {
                    fresh = hold.Fresh.ToArray();
                    hold.Fresh.Clear();
                }
                if (expired)
                    Holds.Remove(block);
                if (target != null)
                    foreach (ClusterIgcDelivery delivery in queue)
                        Delivered.Remove(delivery.OperationId);
            }
            foreach (ClusterIgcDelivery delivery in queue.Concat(fresh))
                if (target != null)
                    Send(target, delivery with { TargetNode = Node });
                else
                {
                    // Past the deadline with no owner in sight, the delivery is lost and the journal says so.
                    ClusterIgcDeliveryResult result = Deliver(delivery, hold.UsesIgc);
                    RecordJournal(delivery, Node, result.Delivered, result.Error);
                }
        }
    }

    /// <summary>
    /// Re-attempts scoped broadcast copies whose listener had not registered again yet. Game thread. A
    /// copy that delivers, or expires, leaves the queue; expiry is journaled as the loss it is.
    /// </summary>
    private static void PumpScopedRetries()
    {
        List<ScopedRetry> due;
        lock (Sync)
        {
            if (ScopedRetries.Count == 0)
                return;
            due = new List<ScopedRetry>(ScopedRetries);
        }
        foreach (ScopedRetry entry in due)
        {
            ClusterIgcDeliveryResult result;
            try
            {
                MyIGCSystemSessionComponent system = MyIGCSystemSessionComponent.Static;
                if (system == null)
                    continue;
                object data = IgcDeliveryCodec.Decode(
                    entry.Delivery.PayloadType,
                    entry.Delivery.Payload
                );
                m_delivering = true;
                bool delivered = system.ClusterDeliverMessage(
                    0,
                    entry.Delivery.Tag,
                    data,
                    entry.Delivery.SourceAddress,
                    entry.Delivery.Distance,
                    entry.Delivery.ListenerScope
                );
                result = new ClusterIgcDeliveryResult(
                    delivered,
                    delivered ? null : "no active listener"
                );
            }
            catch (Exception exception)
            {
                result = new ClusterIgcDeliveryResult(
                    false,
                    SecretRedactor.Redact(exception.Message)
                );
            }
            finally
            {
                m_delivering = false;
            }
            bool expired = ClusterRuntime.LocalMilliseconds > entry.Deadline;
            if (result.Delivered || expired)
            {
                lock (Sync)
                    ScopedRetries.Remove(entry);
                RecordJournal(
                    entry.Delivery,
                    "handover-retry",
                    result.Delivered,
                    result.Delivered
                        ? null
                        : result.Error ?? "listener did not re-register before the deadline"
                );
            }
        }
    }

    public static void Update()
    {
        if (!ClusterRuntime.IsClustered || MySession.Static?.Ready != true)
            return;
        PumpHolds();
        if (ClusterRuntime.LocalMilliseconds < m_nextReport)
            return;
        m_nextReport = ClusterRuntime.LocalMilliseconds + 1000;
        PumpScopedRetries();
        if (ClusterRuntime.IsWorldAuthority)
        {
            // The World Authority owns no units and runs no scripts, so it listens for nothing.
            lock (Sync)
                Reports[Node] = new ClusterIgcListeners(Node, Array.Empty<string>());
            PublishMerged();
        }
        else
            GlobalStateChannel.SendRequest(
                Subsystem,
                IgcDeliveryCodec.WriteListeners(new[] { CaptureLocal() })
            );
    }

    public static void AuthorityChanged(long generation)
    {
        lock (Sync)
        {
            Reports.Clear();
            m_listeners = Array.Empty<ClusterIgcListeners>();
            m_snapshot = IgcDeliveryCodec.WriteListeners(m_listeners);
        }
    }

    public static object Status()
    {
        lock (Sync)
            return new
            {
                node = Node,
                sequence = m_sequence,
                delivered = Delivered.Count,
                buffered = Buffered.Sum(entry => entry.Value.Count),
                holds = Holds.Count,
                held = Holds.Sum(entry => entry.Value.Queue.Count + entry.Value.Fresh.Count),
                heldDiscarded = m_heldDiscarded,
                listeners = m_listeners,
                journal = Journal.ToArray(),
            };
    }

    /// <summary>
    /// Vanilla's own relay evaluation, applied to a remote addressee. The owner relation is checked exactly as
    /// <c>EvaluateConnectionTo</c> does, and reachability is the presence of the destination grid's antenna in the
    /// set of broadcasters the source can reach - which includes the proxy antennas
    /// <see cref="AntennaGraphService"/> installs for remote grids, so a real relay chain is what answers this.
    /// </summary>
    private static bool IsReachable(MyProgrammableBlock source, ClusterIgcEndpoint endpoint)
    {
        if (!source.GetUserRelationToOwner(endpoint.OwnerIdentityId).IsFriendly())
            return false;
        return AntennaGraphService.CanReachGrid(source, endpoint.GridEntityId);
    }

    private static ClusterIgcDelivery NewDelivery(
        MyProgrammableBlock source,
        long addressee,
        string tag,
        string type,
        string payload,
        int distance,
        string target
    )
    {
        return new ClusterIgcDelivery(
            Guid.NewGuid(),
            Node,
            source.EntityId,
            addressee,
            tag,
            type,
            payload,
            distance,
            0,
            target
        );
    }

    /// <summary>
    /// Queues a delivery for its node. False, as for no route, only when that node is too far behind. A dropped delivery
    /// takes no sequence number: a gap would hold back the stream's next ones at the receiver.
    /// The number is per stream, as the receiver orders by <c>(origin, source address)</c> and each target node only ever
    /// sees its own stream: a single node-wide counter would leave a permanent gap in every stream as soon as two
    /// programmable blocks sent.
    /// </summary>
    private static bool Send(string target, ClusterIgcDelivery delivery)
    {
        bool queued,
            start = false;
        lock (Sync)
        {
            if (!Outbox.TryGetValue(target, out Queue<ClusterIgcDelivery> queue))
                queue = Outbox[target] = new Queue<ClusterIgcDelivery>();
            queued = queue.Count < MaxOutboxPerTarget;
            if (queued)
            {
                // A delivery forwarded for a stopped unit keeps its origin and names this node as its first target:
                // the receiver takes it as a stream of its own, so it needs numbers of its own.
                string stream =
                    delivery.Origin
                    + "/"
                    + delivery.SourceAddress.ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + delivery.TargetNode
                    + "/"
                    + target;
                Sequences.TryGetValue(stream, out long sequence);
                Sequences[stream] = ++sequence;
                m_sequence++;
                queue.Enqueue(delivery with { Sequence = sequence });
                start = Sending.Add(target);
            }
        }
        if (!queued)
            RecordJournal(delivery, target, false, "too many deliveries waiting for this node");
        if (start)
            System.Threading.Tasks.Task.Run(() => SendQueued(target));
        return queued;
    }

    private static void SendQueued(string target)
    {
        while (true)
        {
            var next = new List<ClusterIgcDelivery>();
            lock (Sync)
            {
                Queue<ClusterIgcDelivery> queue = Outbox[target];
                if (queue.Count == 0)
                {
                    Sending.Remove(target);
                    return;
                }
                int payload = 0;
                while (
                    queue.Count > 0
                    && (
                        next.Count == 0
                        || payload + queue.Peek().Payload.Length <= MaxRequestPayload
                    )
                )
                {
                    payload += queue.Peek().Payload.Length;
                    next.Add(queue.Dequeue());
                }
            }
            Post(target, next);
        }
    }

    private static void Post(string origin, IReadOnlyList<ClusterIgcDelivery> deliveries)
    {
        string failure;
        try
        {
            (_, string control) = SpawnDirectorService.ResolveNodeControl(origin);
            using StringContent content = new StringContent(
                IgcDeliveryCodec.WriteRequest(deliveries),
                Encoding.UTF8,
                "application/json"
            );
            using HttpResponseMessage response = Transport
                .PostAsync(control.TrimEnd('/') + "/cluster/igc-deliver", content)
                .GetAwaiter()
                .GetResult();
            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (response.IsSuccessStatusCode)
            {
                ClusterIgcDeliveryResult[] results =
                    JsonSerializer.Deserialize<ClusterIgcDeliveryResult[]>(body);
                for (int i = 0; i < deliveries.Count; i++)
                    RecordJournal(deliveries[i], origin, results[i].Delivered, results[i].Error);
                return;
            }
            failure = body;
        }
        catch (Exception exception)
        {
            failure = exception.Message;
        }
        foreach (ClusterIgcDelivery delivery in deliveries)
            RecordJournal(delivery, origin, false, SecretRedactor.Redact(failure));
    }

    /// <summary><paramref name="moved"/>: the delivery waited for its block's unit, here or on the node that stopped
    /// it.</summary>
    private static ClusterIgcDeliveryResult Apply(ClusterIgcDelivery delivery, bool moved)
    {
        try
        {
            MyIGCSystemSessionComponent system =
                MyIGCSystemSessionComponent.Static
                ?? throw new InvalidOperationException("IGC system is not loaded");
            // The addressee of a delivery that waited for its unit had a live IGC context when the unit stopped. The
            // context is runtime state the flip destroys, not a saved property, so recreate it rather than refuse a
            // unicast vanilla would have delivered. A fresh delivery keeps vanilla's semantics: an addressee that
            // never opened IGC receives nothing.
            if (
                delivery.Addressee != 0
                && moved
                && MyEntities.TryGetEntityById(delivery.Addressee, out MyEntity entity)
                && entity is MyProgrammableBlock block
                && !GhostGrids.IsGhost(block)
            )
                system.GetOrMakeContextFor(block);
            object data = IgcDeliveryCodec.Decode(delivery.PayloadType, delivery.Payload);
            bool delivered = system.ClusterDeliverMessage(
                delivery.Addressee,
                delivery.Tag,
                data,
                delivery.SourceAddress,
                delivery.Distance,
                delivery.ListenerScope
            );
            // A scoped copy can land before the block's script registers its listener again: registration is
            // runtime state the flip destroys. Retry until the deadline instead of recording a loss vanilla would
            // not have had.
            if (!delivered && delivery.ListenerScope != 0 && moved)
            {
                lock (Sync)
                    if (
                        !ScopedRetries.Any(entry =>
                            entry.Delivery.OperationId == delivery.OperationId
                        )
                    )
                        ScopedRetries.Add(
                            new ScopedRetry(
                                delivery,
                                ClusterRuntime.LocalMilliseconds + ScopedRetryWindowMilliseconds
                            )
                        );
                return new ClusterIgcDeliveryResult(true, "waiting for listener re-registration");
            }
            return new ClusterIgcDeliveryResult(delivered, delivered ? null : "no active listener");
        }
        catch (Exception exception)
        {
            return new ClusterIgcDeliveryResult(false, SecretRedactor.Redact(exception.Message));
        }
    }

    private static ClusterIgcDeliveryResult Record(
        Guid operationId,
        ClusterIgcDeliveryResult result
    )
    {
        lock (Sync)
        {
            if (Delivered.TryAdd(operationId, result))
            {
                DeliveredOrder.Enqueue(operationId);
                if (DeliveredOrder.Count > MaxDeliveredKeys)
                    Delivered.Remove(DeliveredOrder.Dequeue());
            }
        }
        return result;
    }

    private static void RecordJournal(
        ClusterIgcDelivery delivery,
        string target,
        bool delivered,
        string error
    )
    {
        lock (Sync)
        {
            Journal.Add(
                new
                {
                    operation = delivery.OperationId,
                    sequence = delivery.Sequence,
                    source = delivery.SourceAddress,
                    addressee = delivery.Addressee,
                    tag = delivery.Tag,
                    target,
                    delivered,
                    error,
                }
            );
            if (Journal.Count > MaxJournal)
                Journal.RemoveAt(0);
        }
        Console.WriteLine(
            "[ClusterPlugin] igc send operation="
                + delivery.OperationId
                + " source="
                + delivery.SourceAddress
                + " addressee="
                + delivery.Addressee
                + " tag="
                + delivery.Tag
                + " target="
                + target
                + " delivered="
                + delivered
                + " error="
                + (error ?? "none")
        );
    }

    private static ClusterIgcListeners CaptureLocal()
    {
        string[] tags =
            MyIGCSystemSessionComponent.Static?.ClusterBroadcastTags() ?? Array.Empty<string>();
        return new ClusterIgcListeners(Node, tags.Take(4096).ToArray());
    }

    private static void ReceiveReport(string origin, string payload)
    {
        ClusterIgcListenerSnapshot snapshot = IgcDeliveryCodec.ReadListeners(payload);
        lock (Sync)
            foreach (ClusterIgcListeners node in snapshot.Nodes)
                Reports[origin] = node with { Origin = origin };
        PublishMerged();
    }

    private static void PublishMerged()
    {
        string payload;
        lock (Sync)
        {
            m_listeners = Reports.Values.ToArray();
            payload = m_snapshot = IgcDeliveryCodec.WriteListeners(m_listeners);
        }
        GlobalStateChannel.Publish(Subsystem, payload);
    }

    private static void ApplySnapshot(string payload)
    {
        ClusterIgcListenerSnapshot snapshot = IgcDeliveryCodec.ReadListeners(payload);
        lock (Sync)
        {
            m_listeners = snapshot.Nodes;
            m_snapshot = payload;
        }
    }

    private static string Snapshot()
    {
        lock (Sync)
            return m_snapshot;
    }

    private sealed record ScopedRetry(ClusterIgcDelivery Delivery, double Deadline);
}
