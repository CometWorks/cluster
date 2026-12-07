// SE-2341: the World Authority's choice of one character per identity. A corpse is never a duplicate.
using ClusterPlugin;
using Body = ClusterPlugin.CharacterElection.Body;

int failures = 0;

// D2 (P2-HND-SUICIDE-IN-FLIGHT): the corpse and the respawned body on the same node, the new one current.
Body corpse = new("node-2", 100, Dead: true, Current: false);
Body respawned = new("node-2", 200, Dead: false, Current: true);
var (elected, despawn) = CharacterElection.Elect([corpse, respawned], 100);
Check(elected == respawned, "the respawned body wins over the registered corpse on its node");
Check(despawn.Length == 0, "the corpse next to the respawned body is not despawned");

// D1 (P2-HND-SUICIDE-MOVING): the corpse on the source, still that node's current body, the new one elsewhere.
corpse = new("node-1", 100, Dead: true, Current: true);
respawned = new("node-2", 200, Dead: false, Current: true);
(elected, despawn) = CharacterElection.Elect([corpse, respawned], 100);
Check(
    elected == respawned,
    "a living current body wins over a registered current corpse on another node"
);
Check(despawn.Length == 0, "neither the corpse nor the living body is despawned");

// Dead and waiting on the medical screen: the corpse is the identity's only body and stays elected.
(elected, despawn) = CharacterElection.Elect([corpse], 100);
Check(elected == corpse && despawn.Length == 0, "a lone corpse is elected and kept");

// Two corpses (died twice before the first one despawned): both stay, the newest is elected.
Body older = new("node-1", 50, Dead: true, Current: false);
(elected, despawn) = CharacterElection.Elect([older, corpse], 0);
Check(
    elected == corpse && despawn.Length == 0,
    "two corpses: the newest is elected, neither despawned"
);

// Living duplicates are still despawned as before.
Body ghost = new("node-1", 300, Dead: false, Current: false);
Body wearing = new("node-2", 200, Dead: false, Current: true);
(elected, despawn) = CharacterElection.Elect([ghost, wearing, corpse], 300);
Check(elected == wearing, "the controlled body wins over a registered living ghost");
Check(despawn.SequenceEqual([ghost]), "the living ghost is despawned, the corpse is not");

// A handover: the same entity on both nodes is one body, whatever each node reports.
Body source = new("node-1", 200, Dead: false, Current: false);
Body target = new("node-2", 200, Dead: false, Current: true);
(elected, despawn) = CharacterElection.Elect([source, target], 200);
Check(
    elected.EntityId == 200 && despawn.Length == 0,
    "one entity on two nodes is never its own duplicate"
);

// No registered body: the newest living one, whichever order the nodes reported in.
Body a = new("node-1", 400, Dead: false, Current: false);
Body b = new("node-2", 500, Dead: false, Current: false);
Check(
    CharacterElection.Elect([a, b], 0).Elected == b
        && CharacterElection.Elect([b, a], 0).Elected == b,
    "with nothing registered the newest body wins in either report order"
);

Console.WriteLine(failures == 0 ? "PASS" : $"FAIL ({failures})");
return failures == 0 ? 0 : 1;

void Check(bool condition, string what)
{
    Console.WriteLine((condition ? "ok   " : "FAIL ") + what);
    if (!condition)
        failures++;
}
