using System.Globalization;
using System.Net;

namespace ClusterRegistry;

/// <summary>
/// SE-2942: the unit save copies' routes (UnitSaveDurability.cs). A node asks <c>GET
/// /registry/unit-copies/next?node=&amp;epoch=</c> for the copy to make (a replica directive with <c>Unit</c>, or
/// <c>null</c>), reads the save with <c>GET /registry/unit-copies/save?unit=&amp;stamp=</c> (the stored save as JSON,
/// 409 once a newer save replaced it), writes it to its store and reports it with <c>POST
/// /registry/unit-copies/holders?unit=&amp;stamp=&amp;node=&amp;epoch=&amp;location=</c>. <c>GET
/// /registry/unit-copies/stamp?unit=</c> answers the stamp of the unit's save, so a node loads a unit from its own copy
/// when that is the current save. A directive with <c>Index</c> names the unit index instead (UnitIndex.cs): the node
/// reads it with <c>GET /registry/unit-copies/index</c>, gzipped if it accepts that, and reports it with
/// <c>holders?index=&amp;bytes=</c>, the bytes it took over the link.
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
            case ("next", "GET"):
                WriteJson(
                    context,
                    200,
                    registry.NextUnitCopy(Required(context, "node"), Number("epoch"))
                );
                return;
            case ("stamp", "GET"):
                WriteJson(context, 200, new { stamp = registry.UnitSaveStamp(Number("unit")) });
                return;
            case ("save", "GET"):
                if (registry.UnitSaveForCopy(Number("unit"), Number("stamp")) is { } save)
                    WriteJson(context, 200, save);
                else
                    WriteText(context, 409, "the unit's save has moved on");
                return;
            case ("index", "GET"):
                // SE-3081: mostly digits, so it goes over the link at a quarter of its size. A node of an older build
                // doesn't ask for gzip and gets plain JSON.
                WriteJson(
                    context,
                    200,
                    registry.BuildUnitIndex(),
                    gzip: context.Request.Headers["Accept-Encoding"]?.Contains("gzip") == true
                );
                return;
            case ("holders", "POST") when context.Request.QueryString["index"] != null:
                registry.RegisterUnitIndexCopy(
                    Number("index"),
                    Required(context, "node"),
                    Number("epoch"),
                    long.TryParse(context.Request.QueryString["bytes"], out long bytes) ? bytes : 0
                );
                WriteJson(context, 200, new { kept = true });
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
