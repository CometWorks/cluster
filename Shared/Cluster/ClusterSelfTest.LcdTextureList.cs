using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Sandbox.Definitions;
using Shared.Patches;
using VRage.Game;
using VRage.Game.ObjectBuilders.Definitions;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-3182: the shared list of LCD textures (LcdTextureListPatch) has the same definitions in the same order as the
    /// game's own list, also after a definition is added and removed, and is much faster.
    /// </summary>
    private static void LcdTextureList()
    {
        MyDefinitionManager manager = MyDefinitionManager.Static;
        bool enabled = LcdTextureListPatch.Enabled;
        MyLCDTextureDefinition[] Take(bool shared)
        {
            LcdTextureListPatch.Enabled = shared;
            return manager.GetLCDTexturesDefinitions().ToArray();
        }
        double Milliseconds(bool shared, int calls)
        {
            Take(shared); // warm
            Stopwatch watch = Stopwatch.StartNew();
            for (int i = 0; i < calls; i++)
                manager.GetLCDTexturesDefinitions();
            return watch.Elapsed.TotalMilliseconds;
        }
        void Same(string when) =>
            Assert(
                Take(shared: true).SequenceEqual(Take(shared: false)),
                "the shared list equals the game's list " + when
            );
        var byId =
            (Dictionary<MyDefinitionId, MyDefinitionBase>)
                Traverse
                    .Create(manager)
                    .Property("m_definitions")
                    .Field("m_definitionsById")
                    .GetValue();
        var added = new MyLCDTextureDefinition
        {
            Id = new MyDefinitionId(typeof(MyObjectBuilder_LCDTextureDefinition), "SE-3182"),
        };
        try
        {
            int textures = Take(shared: true).Length;
            Assert(textures > 0, "the world has LCD textures");
            Same("at first");
            byId.Add(added.Id, added);
            Assert(Take(shared: true).Contains(added), "a new definition is in the next list");
            Same("after an addition");
            byId.Remove(added.Id);
            Assert(!Take(shared: true).Contains(added), "a removed one is not");
            Same("after a removal");
            const int Calls = 200;
            double game = Milliseconds(shared: false, Calls),
                cached = Milliseconds(shared: true, Calls);
            Console.WriteLine(
                $"[ClusterPlugin] self-test lcd-texture-list: {textures} textures of {byId.Count} definitions, {Calls} calls: game {game:F2} ms, shared {cached:F2} ms"
            );
            Assert(
                cached * 10 < game,
                $"ten times faster: game {game:F2} ms, shared {cached:F2} ms"
            );
        }
        finally
        {
            byId.Remove(added.Id);
            LcdTextureListPatch.Enabled = enabled;
        }
    }
}
