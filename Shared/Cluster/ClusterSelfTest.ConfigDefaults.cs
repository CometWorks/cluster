using System;
using System.Collections.Generic;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// Every default passes its own key's check. A PUT sends the whole document back, so one default the check refuses
    /// fails every config PUT to the node (SE-2192's handover.fetch=auto did until it got its enumeration).
    /// </summary>
    private static void ConfigDefaultsRules()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("config-defaults: " + message);
        }
        var refused = new List<string>();
        foreach (string key in ClusterConfig.Keys)
            try
            {
                ClusterConfig.Normalize(key, ClusterConfig.DefaultOf(key));
            }
            catch (ArgumentException error)
            {
                refused.Add(error.Message);
            }
        Check(
            refused.Count == 0,
            "every config default passes its key's check: " + string.Join("; ", refused)
        );
        // SE-2946: a document that still sets a retired partition knob reads as if it did not.
        using var document = System.Text.Json.JsonDocument.Parse(
            "{\"partitions.enabled\":\"false\",\"partition.splitDistance\":\"auto\",\"hitch.thresholdMs\":\"100\"}"
        );
        Check(
            ClusterConfig.TryParseDocument(
                document.RootElement,
                out Dictionary<string, string> update,
                out List<string> unknown,
                out _
            )
                && unknown.Count == 0
                && update.Count == 1
                && update["hitch.thresholdMs"] == "100",
            "a retired partition knob is skipped, neither applied nor unknown"
        );
    }
}
