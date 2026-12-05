using System;
using System.Text.Json;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// SE-2036: a heartbeat answer naming a handover-config revision the node has not applied makes it pull the
    /// document, once per revision, and a document it could not fetch or apply is pulled again.
    private static void GatewayConfigPullRules()
    {
        GatewayConfigPull pull = new GatewayConfigPull();
        int fetched = 0,
            applied = 0;
        bool accept = true;
        Func<JsonDocument> fetch = () =>
        {
            fetched++;
            return JsonDocument.Parse("{\"revision\":2,\"values\":{}}");
        };
        Func<JsonElement, bool> apply = _ =>
        {
            applied++;
            return accept;
        };
        bool Offer(string heartbeat)
        {
            using JsonDocument document = JsonDocument.Parse(heartbeat);
            return pull.Offer(document.RootElement, fetch, apply);
        }
        Assert(
            !Offer("{\"State\":\"Active\"}") && fetched == 0,
            "config-pull: an answer without a revision pulled"
        );
        // Revision 0 is a document too: a node that kept values from elsewhere returns to the defaults.
        Assert(
            Offer("{\"HandoverConfigRevision\":0}") && applied == 1,
            "config-pull: first answer"
        );
        Assert(
            !Offer("{\"HandoverConfigRevision\":0}") && fetched == 1,
            "config-pull: pulled twice"
        );
        accept = false;
        Assert(
            Offer("{\"HandoverConfigRevision\":2}") && applied == 2,
            "config-pull: new revision"
        );
        accept = true;
        Assert(
            Offer("{\"HandoverConfigRevision\":2}") && applied == 3,
            "config-pull: a refused document was latched"
        );
        Assert(!Offer("{\"HandoverConfigRevision\":2}") && fetched == 3, "config-pull: latch");
        fetch = () => throw new InvalidOperationException("registry away");
        AssertThrows(
            () => Offer("{\"HandoverConfigRevision\":3}"),
            "config-pull: a failed fetch was swallowed"
        );
        fetch = () =>
        {
            fetched++;
            return JsonDocument.Parse("{\"revision\":3,\"values\":{}}");
        };
        Assert(
            Offer("{\"HandoverConfigRevision\":3}") && fetched == 4 && applied == 4,
            "config-pull: a failed fetch was latched"
        );
    }
}
