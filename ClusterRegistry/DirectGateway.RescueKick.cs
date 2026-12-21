using System.Net;

namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    /// <summary>
    /// SE-2943: whether a node's control-liveness rescue kick (<c>/admission/kick?reason=reconnect&amp;node=</c>) comes
    /// from a node the client's session is not on. Such a node holds a stale binding of the client; its rescue would
    /// force-reconnect the client's session on another node, again and again (units-only region rig r8: a node that
    /// kept a ghost cockpit reconnected the client every 7 to 20 s for 10 minutes). A kick without a node name, or
    /// for a session whose node the Registry doesn't know, is carried out as before.
    /// </summary>
    private bool RescueFromAnotherNode(ClientSession session, string? caller)
    {
        if (string.IsNullOrEmpty(caller) || _registry == null)
            return false;
        string? node;
        try
        {
            node = _registry.GetNodeByEndpoint(session.BackendEndpoint.ToString()).Node;
        }
        catch (ArgumentException)
        {
            return false;
        }
        if (string.Equals(node, caller, StringComparison.OrdinalIgnoreCase))
            return false;
        Console.WriteLine(
            $"Ignored the rescue kick of client {session.ClientId} from {caller}: its session is on {node}"
        );
        return true;
    }

    internal void AddSessionForSelfTest(ulong clientId, IPEndPoint backend) =>
        _clients[clientId] = new ClientSession(clientId, backend);

    internal bool RescueFromAnotherNodeForSelfTest(ulong clientId, string? caller) =>
        RescueFromAnotherNode(_clients[clientId], caller);
}
