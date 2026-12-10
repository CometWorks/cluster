using System;
using VRage.Game;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// Cluster seams of <c>Sandbox.Game.SessionComponents.MySessionComponentResearch</c>;
/// installed by <c>Shared.Patches.MySessionComponentResearchPatch</c>.
/// </summary>
public static class MySessionComponentResearchSeams
{
    /// <summary>After an identity researched a block (vanilla UnlockBlocks): identity, researched block.</summary>
    public static Action<long, MyDefinitionId> ClusterUnlocked;

    /// <summary>After an identity's research was reset.</summary>
    public static Action<long> ClusterReset;

    /// <summary>After one researched block was taken from an identity.</summary>
    public static Action<long, SerializableDefinitionId> ClusterLocked;

    /// <summary>After everyone's research was reset.</summary>
    public static Action ClusterResetAll;
}
