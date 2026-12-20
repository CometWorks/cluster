using System.Globalization;
using System.Net;

namespace ClusterRegistry;

/// <summary>
/// SE-2942: the unit save copies' routes (UnitSaveDurability.cs). A node that took a unit directive from
/// <c>GET /registry/replicas?units=1</c> reads the save with <c>GET /registry/unit-copies/save?unit=&amp;stamp=</c> (the
/// stored save as JSON, 409 once a newer save replaced it), writes it to its store and reports it with
/// <c>POST /registry/unit-copies/holders?unit=&amp;stamp=&amp;node=&amp;epoch=&amp;location=</c>.
/// </summary>
internal sealed partial class DirectGateway
{
    private void HandleUnitCopies(HttpListenerContext context, string path)
    {
        GatewayRegistry registry = _registry!;
        long Number(string key) => long.Parse(Required(context, key), CultureInfo.InvariantCulture);
        string tail = path.Substring("/registry/unit-copies".Length).Trim('/').ToLowerInvariant();
        switch (tail, context.Request.HttpMethod)
        {
            case ("save", "GET"):
                if (registry.UnitSaveForCopy(Number("unit"), Number("stamp")) is { } save)
                    WriteJson(context, 200, save);
                else
                    WriteText(context, 409, "the unit's save has moved on");
                return;
            case ("holders", "POST"):
                WriteJson(
                    context,
                    200,
                    new
                    {
                        kept = registry.RegisterUnitCopy(
                            Number("unit"),
                            Number("stamp"),
                            Required(context, "node"),
                            Number("epoch"),
                            Required(context, "location")
                        ),
                    }
                );
                return;
            default:
                WriteText(context, 404, "unknown unit copy route");
                return;
        }
    }
}
