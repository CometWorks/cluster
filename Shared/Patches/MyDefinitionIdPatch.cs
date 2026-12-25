using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VRage.Game;

namespace Shared.Patches;

/// <summary>
/// SE-3155. The game caches the text of a definition id. Its second cache does the lookup and the add under separate
/// locks, so two threads that miss the same id both add it, and the second add throws. The exception's message is made
/// under the write lock and needs the same text: the thread waits for itself, and every thread that comes to this cache
/// later waits too. The offline credit of two units that loaded at once did that shortly after a node's start, and
/// neither unit was built.
/// <para>The game asks its first cache before that one. Here it is one that knows every id and takes no lock, so the
/// second is never reached. A patch of ToString would not do: the compiler inlines it into busy loops.</para>
/// </summary>
[HarmonyPatch(typeof(MyDefinitionId), nameof(MyDefinitionId.DropToStringCache))]
public static class MyDefinitionIdPatch
{
    private static readonly FieldInfo First = AccessTools.Field(
        typeof(MyDefinitionId),
        "m_cacheFast"
    );

    /// <summary>With the other patches, before the world loads. A game without the field fails the plugin's start.</summary>
    [HarmonyPrepare]
    private static void Install(MethodBase original)
    {
        if (original != null)
            return;
        RuntimeHelpers.RunClassConstructor(typeof(MyDefinitionId).TypeHandle);
        First.SetValue(null, new Texts());
    }

    /// <summary>The game drops both caches when it unloads the definitions.</summary>
    [HarmonyPostfix]
    private static void DropToStringCachePostfix() => First.SetValue(null, new Texts());

    private sealed class Texts : IReadOnlyDictionary<MyDefinitionId, string>
    {
        private readonly ConcurrentDictionary<MyDefinitionId, string> texts = new(
            MyDefinitionId.Comparer
        );

        public string this[MyDefinitionId id] =>
            texts.TryGetValue(id, out string text) ? text : texts[id] = TextOf(id);

        public bool TryGetValue(MyDefinitionId id, out string text)
        {
            text = this[id];
            return true;
        }

        public bool ContainsKey(MyDefinitionId id) => true;

        public int Count => texts.Count;
        public IEnumerable<MyDefinitionId> Keys => texts.Keys;
        public IEnumerable<string> Values => texts.Values;

        public IEnumerator<KeyValuePair<MyDefinitionId, string>> GetEnumerator() =>
            texts.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>The same text as the game's.</summary>
        private static string TextOf(MyDefinitionId id)
        {
            string type = id.TypeId.IsNull ? "(null)" : id.TypeId.ToString();
            string subtype = id.SubtypeName;
            return type + "/" + (string.IsNullOrEmpty(subtype) ? "(null)" : subtype);
        }
    }
}
