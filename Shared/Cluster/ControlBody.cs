#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace ClusterProtocol;

internal static class ControlBody
{
    // Read once per request. The whole UTF-8 body is one value, and field only names the v1 query fallback.
    public static string? Read(HttpListenerContext context, string field)
    {
        if (!context.Request.HasEntityBody)
            return context.Request.QueryString[field];
        return HttpListenerBodyRead.ReadText(context);
    }

    public static bool DispatchAdoption(
        HttpListenerContext context,
        Action serve,
        Action<Exception> failed
    )
    {
        if (context.Request.HttpMethod != "POST" || !context.Request.HasEntityBody)
            return false;
        string path = context.Request.Url!.AbsolutePath.TrimEnd('/');
        if (
            !path.EndsWith("/adopt-ready", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith("/adopt", StringComparison.OrdinalIgnoreCase)
        )
            return false;
        return ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                serve();
            }
            catch (Exception error)
            {
                failed(error);
            }
        });
    }

    public readonly record struct ZoneOptions(
        long GridId,
        string? Name,
        double Margin,
        bool DryRun,
        HashSet<long> Exclude
    );

    public static ZoneOptions ReadZoneOptions(HttpListenerContext context)
    {
        var fields = new NameValueCollection(context.Request.QueryString);
        if (context.Request.HasEntityBody)
            fields.Add(Metadata(context));
        if (fields.GetValues(null) is not null)
            throw new ArgumentException("Expected name=value for each zone parameter");
        foreach (string key in new[] { "gridId", "name", "margin", "dryRun", "exclude" })
            if (fields.GetValues(key) is { Length: > 1 })
                throw new ArgumentException("Duplicate zone parameter " + key);
        bool dryRun = fields["dryRun"]?.ToLowerInvariant() switch
        {
            "1" or "true" => true,
            null or "0" or "false" => false,
            _ => throw new ArgumentException("Invalid dryRun value"),
        };
        long gridId = long.Parse(fields["gridId"] ?? "0", CultureInfo.InvariantCulture);
        string? name = fields["name"];
        if (gridId == 0 && string.IsNullOrEmpty(name))
            throw new ArgumentException("Missing gridId or name");
        double margin = double.Parse(fields["margin"] ?? "25", CultureInfo.InvariantCulture);
        var exclude = (fields["exclude"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(id => long.Parse(id, CultureInfo.InvariantCulture))
            .ToHashSet();
        return new ZoneOptions(gridId, name, margin, dryRun, exclude);
    }

    public static string TakeCrew(ref string state)
    {
        int end = state.IndexOf('\n');
        if (end <= 0)
            throw new ArgumentException("Missing import crew");
        string crew = state.Substring(0, end);
        state = state.Substring(end + 1);
        return crew;
    }

    // Save and voxel registrations already build escaped fields. Split before HttpClient constructs a Uri.
    public static Task<HttpResponseMessage> PostMetadataAsync(HttpClient client, string url)
    {
        int start = url.IndexOf('?');
        if (start < 0)
            return client.PostAsync(url, null);
        var route = new List<string>();
        var metadata = new List<string>();
        foreach (string field in url.Substring(start + 1).Split('&'))
        {
            int separator = field.IndexOf('=');
            string key = separator < 0 ? field : field.Substring(0, separator);
            (key is "storage" or "location" or "homes" or "partitions" ? metadata : route).Add(
                field
            );
        }
        if (metadata.Count == 0)
            return client.PostAsync(url, null);
        return client.PostAsync(
            url.Substring(0, start) + (route.Count == 0 ? "" : "?" + string.Join("&", route)),
            new StringContent(
                string.Join("&", metadata),
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            )
        );
    }

    public static NameValueCollection Metadata(HttpListenerContext context)
    {
        if (!context.Request.HasEntityBody)
            return context.Request.QueryString;
        return HttpUtility.ParseQueryString(HttpListenerBodyRead.ReadText(context));
    }

    public static string Required(NameValueCollection fields, string key) =>
        fields[key] ?? throw new ArgumentException("Missing request field " + key);
}
