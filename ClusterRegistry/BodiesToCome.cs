using System.Collections.Concurrent;

namespace ClusterRegistry;

/// <summary>
/// SE-3398: a player whose body leaves a retiring node alone comes to a node that may have nothing of what is around them,
/// a hot spare for one. The client keeps its grids, but they stood still for 25 s until the spare had built them. So the
/// receiver gets the grids around the body in its list before the body comes, and the body waits until they are there,
/// at most <c>flip.readyWaitSeconds</c>.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>What a node lacks of the list it was given at <paramref name="AsOf"/> (Registry time).</summary>
    internal sealed record LackedGrids(long AsOf, long[] Grids);

    private readonly ConcurrentDictionary<string, (long Epoch, LackedGrids Lacked)> _lackedGrids =
        new();

    private sealed class BodyToCome
    {
        public required string Receiver;

        /// <summary>Registry time (ms).</summary>
        public required long Since;

        /// <summary>The grids around the body that other nodes than the receiver have; null before the first list.</summary>
        public HashSet<long>? Around;
    }

    /// <summary>By client. Only the placement pass uses it.</summary>
    private readonly Dictionary<ulong, BodyToCome> _bodiesToCome = [];

    private void ForgetBodiesToCome(IEnumerable<ulong> alone)
    {
        if (_bodiesToCome.Count == 0)
            return;
        foreach (ulong gone in _bodiesToCome.Keys.Except(alone).ToArray())
            _bodiesToCome.Remove(gone);
    }

    /// <summary>The places of these bodies as if they were on their receivers already. Notes what is around each.</summary>
    private IEnumerable<PlayerPlace> BodiesToCome(
        CharacterPlace[] places,
        Func<PlayerPlace, Dictionary<string, GridView[]>> around
    )
    {
        foreach (CharacterPlace place in places)
        {
            if (!_bodiesToCome.TryGetValue(place.Client, out BodyToCome? body))
                continue;
            PlayerPlace there = new(body.Receiver, place.X, place.Y, place.Z, place.Speed);
            body.Around =
            [
                .. around(there)
                    .GetValueOrDefault(body.Receiver, [])
                    // A node that stands still sends nothing now.
                    .Where(view => !view.Silent)
                    .SelectMany(view => view.Grids),
            ];
            yield return there;
        }
    }

    /// <summary>SE-3445: the receiver a body waits for already, while that node serves and stays. Without a hot spare the
    /// node with the fewest units changes during a drain, and each change started the wait over. The hot
    /// spare a rotation put in the closing node's place goes before it (<see cref="DrainBodiesAlone"/>).</summary>
    private string? ReceiverOfBody(
        ulong client,
        HashSet<string> served,
        HashSet<string> retiring
    ) =>
        _bodiesToCome.TryGetValue(client, out BodyToCome? body)
        && served.Contains(body.Receiver)
        && !retiring.Contains(body.Receiver)
            ? body.Receiver
            : null;

    private bool BodyWaitsForGrids(GatewayRegistry registry, ulong client, string receiver)
    {
        // Nobody watches an offline player's surroundings, and without placement there are no lists.
        if (
            !UnitPlacementOn
            || !_clients.TryGetValue(client, out ClientSession? session)
            || session.Client == null
        )
            return false;
        long epoch = registry.Nodes().FirstOrDefault(x => x.Node == receiver)?.Epoch ?? 0;
        LackedGrids? lacked =
            _lackedGrids.TryGetValue(receiver, out var last) && last.Epoch == epoch
                ? last.Lacked
                : null;
        long now = registry.NowMs;
        if (!_bodiesToCome.TryGetValue(client, out BodyToCome? body) || body.Receiver != receiver)
            _bodiesToCome[client] = body = new BodyToCome { Receiver = receiver, Since = now };
        bool waits = LacksAround(
            body.Around,
            lacked,
            body.Since,
            now,
            (long)(1000 * HandoverSetting("flip.readyWaitSeconds", 30))
        );
        if (!waits && now - body.Since > 5000)
            Console.WriteLine(
                $"Character of client {client}: waited {now - body.Since} ms for {receiver} to have the {body.Around?.Count ?? 0} grids around it, {body.Around?.Count(id => lacked?.Grids.Contains(id) == true) ?? 0} still missing"
            );
        return waits;
    }

    /// <summary>Whether the receiver still has to get a grid around the body. <paramref name="lacked"/> is null for a node of
    /// an older build, which doesn't say.</summary>
    internal static bool LacksAround(
        IReadOnlySet<long>? around,
        LackedGrids? lacked,
        long since,
        long now,
        long most
    ) =>
        lacked != null
        && now - since < most
        && (around == null || lacked.AsOf <= since || lacked.Grids.Any(around.Contains));
}
