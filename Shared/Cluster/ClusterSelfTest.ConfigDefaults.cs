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
        Check(
            ClusterConfig.Normalize("handover.fetch", "Direct") == "direct",
            "handover.fetch takes auto, direct or via-gateway"
        );
    }
}
