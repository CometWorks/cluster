using System;
using System.Collections.Generic;

namespace ClusterPlugin;

/// <summary>
/// SE-2850: a node's side of one unit's ownership, the node handlers of the GhostFlip model (Models/GhostFlip) that
/// guard what the Registry sends in the heartbeat answer. It holds no game state: the pre-sync (SE-2851) and the flip
/// (SE-2852) ask it before they act and set <see cref="Role"/> as they go. <see cref="Report"/> is the unit's entry in the
/// heartbeat (ClusterRegistry UnitReport) and <see cref="Apply"/> takes the answer's messages (UnitMessage).
/// </summary>
internal sealed class UnitNodeState
{
    public const string Ghost = "ghost";
    public const string Shadow = "shadow";
    public const string Sim = "sim";
    public const string Stopped = "stopped";

    /// <summary>SE-2880: an owner unloading the unit; it holds the final state until the Registry takes the unit
    /// offline or refuses.</summary>
    public const string Parked = "parked";

    public enum Decision
    {
        /// <summary>Outdated: not newer than what this node acted on, or naming it from before the grant it has taken.</summary>
        Ignored,

        /// <summary>This node owns the unit at <see cref="Epoch"/>: it starts from the newest copy it can reach.</summary>
        Owner,

        /// <summary>Another node owns the unit: this node drops what it holds and keeps a ghost.</summary>
        Dropped,

        /// <summary>Another node owns the unit, but this node may not drop its copy yet (its final state is not saved).</summary>
        Wait,
    }

    public UnitNodeState(long unit) => Unit = unit;

    /// <summary>
    /// SE-2943: the reconcile the game thread runs for <paramref name="unit"/> once it gets to it. It reads the node's
    /// role through <paramref name="stateOf"/> when it runs, not when it is queued: a flip target queues one as the
    /// shadow, its end marker can start the unit before the game thread runs it, and a stale "shadow" would close the
    /// grids the node has just started.
    /// </summary>
    public static Action ReconcileLater(
        long unit,
        Func<long, (string Role, long Epoch)> stateOf,
        Action<long, string, long> reconcile
    ) =>
        () =>
        {
            (string role, long epoch) = stateOf(unit);
            reconcile(unit, role, epoch);
        };

    /// <summary>SE-2852: whether a node in <paramref name="role"/> closes the unit's live grids here: another node owns
    /// the unit. The owner (sim), a stopped source and a parked owner keep them.</summary>
    public static bool ClosesGrids(string role) => role is not (Sim or Stopped or Parked);

    /// <summary>SE-2965: whether a node in <paramref name="role"/> closes the live root grid of
    /// <paramref name="unit"/>, the grid with the unit's id: only while it counts that grid in the unit or in none
    /// (<paramref name="countedIn"/>, 0 for none). Counted in another unit, the grid was merged into it (a ship docked
    /// to a station): the unit ended, the node forgot it, which reads as a ghost, and the grid belongs to the unit
    /// that took it.</summary>
    public static bool ClosesGrids(string role, long unit, long countedIn) =>
        ClosesGrids(role) && (countedIn == 0 || countedIn == unit);

    /// <summary>SE-2939 (gap 12): the node simulates, shadows, holds stopped or parked, or was granted this unit, so
    /// it runs at full rate, never dormant. Only a plain ghost lets it sleep.</summary>
    public bool KeepsNodeAwake => Role != Ghost || FlipGrant > 0;

    /// <summary>SE-2996: this node simulates the unit and no grant moves it away, so a plugin may store, remove or move
    /// its grids here. Not for a ghost or shadow (another node simulates the unit), a stopped or parked unit (its final
    /// state is taken) or a unit granted to another node (the flip takes it at any moment).</summary>
    public bool Acts => Role == Sim && FlipGrant == 0;

    public long Unit { get; }

    /// <summary><see cref="Ghost"/>, <see cref="Shadow"/>, <see cref="Sim"/>, <see cref="Stopped"/> or
    /// <see cref="Parked"/>.</summary>
    public string Role { get; set; } = Ghost;

    /// <summary>The unit epoch <see cref="Role"/> belongs to (the model's <c>uep</c>).</summary>
    public long Epoch { get; set; }

    /// <summary>The newest epoch this node acted on (<c>seen</c>).</summary>
    public long Seen { get; private set; }

    /// <summary>The newest grant epoch this node promised the Registry never to start at (<c>refused</c>).</summary>
    public long Refused { get; private set; }

    /// <summary>The newest decision epoch handled, acted on or ignored; the Registry stops repeating those.</summary>
    public long Handled { get; private set; }

    /// <summary>The grant this node took as the source (<c>flip.g</c>), 0 without one, and its target.</summary>
    public long FlipGrant { get; private set; }
    public string FlipTarget { get; private set; }

    /// <summary>A stopped source or a shadow without an end marker asks the Registry (set by the flip).
    /// A shadow's question is about its grant and ends with it.</summary>
    public bool Query { get; set; }

    /// <summary>A grant given back after the last announcement went unanswered, repeated until a newer message.</summary>
    public long Abandoned { get; private set; }

    /// <summary>The answer to the latest probe, repeated while the Registry keeps probing.</summary>
    public (long Grant, bool Started, bool Shadow)? Answer { get; private set; }

    /// <summary>SE-2880: the number of the unload this node parked the unit for (the model's <c>flip.att</c> while
    /// parked), 0 when it is not parked.</summary>
    public long Unload { get; private set; }

    /// <summary>SE-2880 (the model's <c>unlSeen</c>): the newest unload this node parked for. An older or repeated
    /// one is not acted on again: after a refusal its message may still arrive.</summary>
    public long UnloadSeen { get; private set; }

    /// <summary>SE-2880: the stamp of the parked unit's final state once it is saved; the node then offers the unit
    /// on every heartbeat until the Registry answers. 0 while the save is on its way.</summary>
    public long OfferStamp { get; private set; }

    /// <summary>OnDecision. <paramref name="mayDrop"/>: a stopped source or a parked owner has saved its final state
    /// (decision 2). The Registry names no owner (<paramref name="owner"/> empty) for an offline unit.</summary>
    public Decision OnDecision(long epoch, string owner, string self, bool mayDrop)
    {
        bool mine = owner == self;
        // Finding 5: a decision naming this node from before the grant it has taken is outdated by that grant.
        if (epoch <= Seen || (mine && epoch <= FlipGrant))
        {
            Handled = Math.Max(Handled, epoch);
            return Decision.Ignored;
        }
        if (!mine && !mayDrop)
            return Decision.Wait;
        Seen = epoch;
        Handled = Math.Max(Handled, epoch);
        FlipGrant = 0;
        FlipTarget = null;
        Query = false;
        Abandoned = 0;
        Unload = 0;
        OfferStamp = 0;
        if (mine)
        {
            Role = Sim;
            Epoch = epoch;
            return Decision.Owner;
        }
        Role = Ghost;
        return Decision.Dropped;
    }

    /// <summary>OnGrant: the owner takes a grant once. True when the pre-sync to <paramref name="target"/> starts.</summary>
    public bool OnGrant(long epoch, string target)
    {
        if (Role != Sim || epoch <= Epoch || epoch <= FlipGrant || epoch <= Seen)
            return false;
        FlipGrant = epoch;
        FlipTarget = target;
        Abandoned = 0;
        return true;
    }

    /// <summary>OnGrantOver (SE-2849): the Registry says that the grant of this shadow is no longer pending, or that the
    /// unit has ended. The shadow of a newer grant stays, and a late state of this one is refused.</summary>
    public void OnGrantOver(long grant)
    {
        if (Role != Shadow || Epoch != grant)
            return;
        Role = Ghost;
        Refused = Math.Max(Refused, grant);
        Query = false;
    }

    /// <summary>OnProbe: the answer binds this node. Not started is a promise never to start at that grant. An owner
    /// that started at the grant and has parked since still answers started (SE-2969): a refused offer thaws it at that
    /// epoch.</summary>
    public (long Grant, bool Started, bool Shadow) OnProbe(long grant)
    {
        bool started = (Role == Sim || Role == Parked) && Epoch == grant;
        bool shadow = Role == Shadow && Epoch == grant;
        if (!started)
            Refused = Math.Max(Refused, grant);
        Answer = (grant, started, shadow);
        return Answer.Value;
    }

    /// <summary>OnDelta's guard: a snapshot or delta of <paramref name="grant"/> may build or update the shadow.</summary>
    public bool MayShadow(long grant) => grant > Refused && grant > Seen;

    /// <summary>
    /// OnDelta (SE-2851): a snapshot or delta of <paramref name="grant"/> with <paramref name="stamp"/> builds or
    /// updates the shadow, whose state so far has stamp <paramref name="held"/>. True when it may; the node is then the
    /// grant's shadow.
    /// </summary>
    public bool OnDelta(long grant, long stamp, long held)
    {
        if (!MayShadow(grant))
            return false;
        if (!(Role == Ghost || Role == Shadow && (Epoch < grant || Epoch == grant && held < stamp)))
            return false;
        // SE-3446: a question about an older grant would end this one.
        if (Epoch != grant)
            Query = false;
        Role = Shadow;
        Epoch = grant;
        return true;
    }

    /// <summary>OnEnd's guard: the end marker of <paramref name="grant"/> may start this node.</summary>
    public bool MayStart(long grant) =>
        Role == Shadow && Epoch == grant && grant > Refused && grant > Seen;

    /// <summary>OnAnnounce's guard (SE-2852): the shadow of <paramref name="grant"/> acks an announced T.</summary>
    public bool MayAck(long grant) => Role == Shadow && Epoch == grant && grant > Refused;

    /// <summary>AtT with the ack (SE-2852): the source stops and holds the final state. True when it may.</summary>
    public bool Stop(long grant)
    {
        if (Role != Sim || FlipGrant != grant || grant == 0)
            return false;
        Role = Stopped;
        return true;
    }

    /// <summary>OnEnd (SE-2852): the end marker of <paramref name="grant"/> starts this node. True when it started.</summary>
    public bool OnEnd(long grant)
    {
        if (!MayStart(grant))
            return false;
        Role = Sim;
        Epoch = grant;
        Seen = grant;
        Query = false;
        return true;
    }

    /// <summary>
    /// OnStarted (SE-2852): the grant's target started; a stopped source whose final state is saved drops its copy.
    /// True when it did.
    /// </summary>
    public bool OnStarted(long grant, bool saved)
    {
        if (Role != Stopped || FlipGrant != grant || !saved)
            return false;
        Role = Ghost;
        Seen = Math.Max(Seen, grant);
        FlipGrant = 0;
        FlipTarget = null;
        Query = false;
        return true;
    }

    /// <summary>Abandon: out of announcements, the source keeps the unit and gives the grant back.</summary>
    public void Abandon()
    {
        Abandoned = FlipGrant;
        Seen = Math.Max(Seen, FlipGrant);
        FlipGrant = 0;
        FlipTarget = null;
    }

    /// <summary>
    /// OnUnload (SE-2880): placement unloads the unit. The owner at <paramref name="epoch"/> parks it, unless it is in a
    /// flip. True when it parked: the caller takes the final state, closes the grids and saves it.
    /// </summary>
    public bool Park(long epoch, long unload)
    {
        if (Role != Sim || Epoch != epoch || FlipGrant != 0 || unload <= UnloadSeen)
            return false;
        Role = Parked;
        Unload = unload;
        UnloadSeen = unload;
        OfferStamp = 0;
        return true;
    }

    /// <summary>
    /// Unpark (SE-3005): the owner took the unload <paramref name="unload"/> and found no grid of the unit to park (the
    /// game closed them after the park was let through, or the unit's resume has not built them yet). It simulates on
    /// with nothing saved and nothing offered. The unit pass ends a unit whose grids are gone; a unit that was still
    /// loading parks for the Registry's next unload, as after a refusal (this one is not acted on again). True when it
    /// unparked. With <paramref name="again"/> the unload counts as not heard yet, and the Registry's next repeat of it
    /// parks the unit: a grid docked to the unit has to be taken in first.
    /// </summary>
    public bool Unpark(long unload, bool again = false)
    {
        if (Role != Parked || Unload != unload || OfferStamp != 0)
            return false;
        if (again)
            UnloadSeen = unload - 1;
        Role = Sim;
        Unload = 0;
        return true;
    }

    /// <summary>ParkSave (SE-2880): the parked final state with <paramref name="stamp"/> is saved; Offer starts.</summary>
    public bool OnParkSaved(long unload, long stamp)
    {
        if (Role != Parked || Unload != unload)
            return false;
        OfferStamp = stamp;
        return true;
    }

    /// <summary>OnRefuse (SE-2880): a refusal of this unload thaws the unit. True when the caller simulates it again.</summary>
    public bool OnRefuse(long epoch, long unload)
    {
        if (Role != Parked || Epoch != epoch || Unload != unload)
            return false;
        Role = Sim;
        Unload = 0;
        OfferStamp = 0;
        return true;
    }

    /// <summary>
    /// The answer's messages for this unit, in order. A probe that is no longer sent ends the repeated answer.
    /// <paramref name="onGrant"/> is called with the target when a grant is taken.
    /// </summary>
    public void Apply(
        IEnumerable<(string Type, long Epoch, string Node, long Number)> messages,
        string self,
        bool mayDrop,
        Action<string> onGrant = null,
        Action<long> onUnload = null,
        Action onRefuse = null,
        Func<long, bool> mayPark = null,
        bool finalPassStarted = false
    )
    {
        bool probed = false;
        foreach ((string type, long epoch, string node, long number) in messages)
            switch (type)
            {
                case "unload":
                    // After the final pass closes the grids, a late park would overwrite their save with an empty one.
                    if (finalPassStarted)
                        break;
                    // The owner may hold the park back (its offline profile still observes the unit); the Registry
                    // repeats the unload, which the model's OnUnload allows to be taken late.
                    if (
                        Role == Sim
                        && Epoch == epoch
                        && FlipGrant == 0
                        && number > UnloadSeen
                        && mayPark?.Invoke(number) == false
                    )
                        break;
                    if (Park(epoch, number))
                        onUnload?.Invoke(number);
                    break;
                case "refuse":
                    if (OnRefuse(epoch, number))
                        onRefuse?.Invoke();
                    break;
                case "decision":
                    OnDecision(epoch, node, self, mayDrop);
                    break;
                case "over":
                    OnGrantOver(epoch);
                    break;
                case "grant":
                    if (OnGrant(epoch, node))
                        onGrant?.Invoke(node);
                    break;
                case "probe":
                    OnProbe(epoch);
                    probed = true;
                    break;
            }
        if (!probed)
            Answer = null;
    }

    /// <summary>
    /// The unit's heartbeat entry, or null when the node holds nothing of it and has nothing to say. A simulating node
    /// reports its role on every heartbeat, which repeats "started" until the Registry's row has moved. A parked owner
    /// whose final state is saved offers the unit (<c>Offer</c>: the unload and the saved stamp).
    /// </summary>
    public (
        string Role,
        long Epoch,
        long Handled,
        bool Query,
        long Abandoned,
        (long Grant, bool Started, bool Shadow)? Answer,
        (long Unload, long Stamp)? Offer
    )? Report() =>
        Role == Ghost && Handled == 0 && !Query && Abandoned == 0 && Answer == null
            ? null
            : (
                Role,
                Epoch,
                Handled,
                Query,
                Abandoned,
                Answer,
                Role == Parked && OfferStamp > 0 ? (Unload, OfferStamp) : null
            );
}
