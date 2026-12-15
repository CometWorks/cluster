#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Web;

namespace ClusterProtocol;

internal static class ControlBody
{
    // A v1 sender supplies a query parameter. New senders use UTF-8 without URL escaping.
    public static string? Read(HttpListenerContext context, string field)
    {
        if (!context.Request.HasEntityBody)
            return context.Request.QueryString[field];
        return ReadText(context);
    }

    private static string ReadText(HttpListenerContext context)
    {
        byte[] bytes = HttpListenerBodyRead.ReadAll(context);
        if (context.Request.ContentLength64 >= 0 && bytes.Length != context.Request.ContentLength64)
            throw new System.IO.EndOfStreamException("Incomplete control request");
        return Encoding.UTF8.GetString(bytes);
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
        return HttpUtility.ParseQueryString(ReadText(context));
    }

    public static string Required(NameValueCollection fields, string key) =>
        fields[key] ?? throw new ArgumentException("Missing request field " + key);
}
