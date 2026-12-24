using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.IntergridCommunication;
using Sandbox.Game.Gui;
using Sandbox.ModAPI.Ingame;
using Sandbox.ModAPI.Interfaces;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;
using ITerminalAction = Sandbox.ModAPI.Interfaces.ITerminalAction;

namespace ClusterPlugin;

/// <summary>A script holds something the codec does not carry; the script then starts again from its storage.</summary>
public sealed class ScriptMemoryException : Exception
{
    public ScriptMemoryException(string message)
        : base(message) { }
}

/// <summary>
/// SE-3050: the memory of a running programmable block script as bytes, and back into a new instance of the same script
/// on another node. The script's own objects, collections and plain values are copied field by field. What belongs to
/// the game goes as a name the other node resolves: a block by its entity id, an inventory by its owner and index, a
/// message listener by its tag.
///
/// Both nodes compile the same program text, so the script's types, fields and lambdas have the same names. A
/// reference to a block that is gone (<see cref="Missing"/>) becomes null, and leaves the lists and dictionaries it
/// was in: a script expects a closed block there, which it skips.
///
/// Hash containers are filled again entry by entry, because string hashes differ between processes. Anything else that
/// is not known to be safe throws <see cref="ScriptMemoryException"/>.
/// </summary>
public static class ScriptMemoryCodec
{
    private const byte Version = 1;
    private const int MaxObjects = 200_000;
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxMilliseconds = 100;

    private const BindingFlags Declared =
        BindingFlags.Instance
        | BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.DeclaredOnly;
    private const BindingFlags DeclaredStatic =
        BindingFlags.Static
        | BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.DeclaredOnly;

    private enum Kind : byte
    {
        Missing,
        Object,
        Array,
        Plain,
        Box,
        Text,
        Delegate,
        Hash,
        Builder,
        Regex,
        Type,
        Culture,
        Comparer,
        Static,
        Runtime,
        World,
        Echo,
        Igc,
        Terminal,
        Program,
        Entity,
        Slim,
        Inventory,
        Surface,
        Component,
        Action,
        Property,
        Group,
        Broadcast,
        Unicast,
    }

    private sealed class ByReference : IEqualityComparer<object>
    {
        public static readonly ByReference Instance = new ByReference();

        bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);

        int IEqualityComparer<object>.GetHashCode(object value) =>
            RuntimeHelpers.GetHashCode(value);
    }

    private static readonly Dictionary<string, object> Comparers = new Dictionary<string, object>
    {
        ["ordinal"] = StringComparer.Ordinal,
        ["ordinal-i"] = StringComparer.OrdinalIgnoreCase,
        ["invariant"] = StringComparer.InvariantCulture,
        ["invariant-i"] = StringComparer.InvariantCultureIgnoreCase,
    };

    // ---------------------------------------------------------------- which types, which fields

    /// <summary>The field tables of one run. They name script types, which must not outlive their assembly.</summary>
    private sealed class Layouts
    {
        private readonly Dictionary<Type, FieldInfo[]> known = new Dictionary<Type, FieldInfo[]>();

        public FieldInfo[] Of(Type type)
        {
            if (!known.TryGetValue(type, out FieldInfo[] fields))
                known[type] = fields = FieldsOf(type);
            return fields;
        }
    }

    /// <summary>The instance fields of a type and its bases, up to the script's base class.</summary>
    private static FieldInfo[] FieldsOf(Type type)
    {
        var fields = new List<FieldInfo>();
        for (
            Type at = type;
            at != null && at != typeof(object) && at != typeof(MyGridProgram);
            at = at.BaseType
        )
            fields.AddRange(at.GetFields(Declared).OrderBy(field => field.Name));
        foreach (FieldInfo field in fields)
            if (
                field.FieldType.IsPointer
                || field.FieldType.IsByRef
                || field.FieldType == typeof(IntPtr)
                || field.FieldType == typeof(UIntPtr)
            )
                throw new ScriptMemoryException("a pointer in " + type.FullName);
        return fields.ToArray();
    }

    /// <summary>Whether an object of this class is only its fields: nothing else in the process knows it.</summary>
    private static bool Copies(Type type, Assembly script)
    {
        if (type.IsArray || type.IsValueType || type.Assembly == script)
            return true;
        // These store string hashes, which are different in every process.
        for (Type at = type; at != null; at = at.BaseType)
            if (HashedByName.Contains(at.Name))
                return false;
        string space = type.Namespace ?? "";
        return space.StartsWith("System.Collections", StringComparison.Ordinal)
            || space == "System.Linq"
            || space == "System" && (Outer(type) == typeof(Random) || IsTuple(type))
            || space == "VRageMath"
            || space == "VRage.Collections"
            || space == "VRage.Scripting.MemorySafeTypes"
            || space == "VRage.Game.ModAPI.Ingame.Utilities";
    }

    private static readonly HashSet<string> HashedByName = new HashSet<string>
    {
        "Hashtable",
        "MemorySafeHashtable",
        "ImmutableDictionary`2",
        "ImmutableHashSet`1",
        "Lookup`2",
    };

    private static Type Outer(Type type)
    {
        while (type.DeclaringType != null)
            type = type.DeclaringType;
        return type;
    }

    private static bool IsTuple(Type type) =>
        type.FullName?.StartsWith("System.Tuple`", StringComparison.Ordinal) == true;

    private static bool IsPlain(Type type) =>
        type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr)
        || type.IsEnum
        || type == typeof(decimal);

    /// <summary>The Dictionary or HashSet a type is or derives from, or null.</summary>
    private static Type HashBase(Type type)
    {
        for (Type at = type; at != null; at = at.BaseType)
            if (at.IsGenericType)
            {
                Type definition = at.GetGenericTypeDefinition();
                if (definition == typeof(Dictionary<,>) || definition == typeof(HashSet<>))
                    return at;
            }
        return null;
    }

    private static Type ListBase(Type type)
    {
        for (Type at = type; at != null; at = at.BaseType)
            if (at.IsGenericType && at.GetGenericTypeDefinition() == typeof(List<>))
                return at;
        return null;
    }

    /// <summary>A struct that walks a hash container: its position there counts slots, which a refill renumbers.</summary>
    private static bool IsHashEnumerator(Type type) =>
        type.IsValueType
        && type.Name == "Enumerator"
        && type.DeclaringType is { } outer
        && (
            outer == typeof(Dictionary<,>)
            || outer == typeof(HashSet<>)
            || outer.DeclaringType == typeof(Dictionary<,>)
        );

    /// <summary>A private field by its .NET name or its .NET Framework name.</summary>
    private static FieldInfo Private(Type type, string name)
    {
        FieldInfo field = type.GetField("_" + name, Declared) ?? type.GetField(name, Declared);
        return field ?? throw new ScriptMemoryException("no field " + name + " in " + type.Name);
    }

    // ---------------------------------------------------------------- the game objects of a script

    private static object Unwrap(object value, out bool proxied)
    {
        // The Performance plugin hands scripts one proxy per game object (its ScriptProxies).
        Type type = value.GetType();
        FieldInfo target =
            type.BaseType?.Name == "ProxyBase" ? type.BaseType.GetField("Target") : null;
        proxied = target != null;
        return proxied ? target.GetValue(value) : value;
    }

    /// <summary>The wrap function of the plugin that wrapped the script's own block, or null.</summary>
    private static Func<object, object> Wrapper(object me)
    {
        Unwrap(me, out bool proxied);
        if (!proxied)
            return null;
        MethodInfo wrap = me.GetType()
            .BaseType.Assembly.GetType("Shared.Patches.ScriptProxies")
            ?.GetMethod("Wrap", BindingFlags.Public | BindingFlags.Static);
        if (wrap == null)
            throw new ScriptMemoryException("the script proxies have no Wrap");
        return (Func<object, object>)wrap.CreateDelegate(typeof(Func<object, object>));
    }

    private static object ActionOrProperty(Type block, string id, bool action) =>
        action
            ? MyTerminalControlFactory.GetActions(block).FirstOrDefault(item => item.Id == id)
            : MyTerminalControlFactory
                .GetControls(block)
                .FirstOrDefault(item => item is ITerminalProperty && item.Id == id);

    // ---------------------------------------------------------------- types by name

    private static void WriteType(BinaryWriter writer, Type type, Assembly script)
    {
        if (type.IsArray)
        {
            writer.Write((byte)'[');
            writer.Write((byte)type.GetArrayRank());
            WriteType(writer, type.GetElementType(), script);
        }
        else if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            writer.Write((byte)'<');
            WriteType(writer, type.GetGenericTypeDefinition(), script);
            Type[] arguments = type.GetGenericArguments();
            writer.Write((byte)arguments.Length);
            foreach (Type argument in arguments)
                WriteType(writer, argument, script);
        }
        else
        {
            if (type.FullName == null)
                throw new ScriptMemoryException("the open type " + type.Name);
            writer.Write((byte)(type.Assembly == script ? '!' : '.'));
            if (type.Assembly != script)
                writer.Write(type.Assembly.GetName().Name ?? "");
            writer.Write(type.FullName);
        }
    }

    private static Type ReadType(
        BinaryReader reader,
        Assembly script,
        Dictionary<string, Assembly> assemblies
    )
    {
        char kind = (char)reader.ReadByte();
        if (kind == '[')
        {
            int rank = reader.ReadByte();
            Type element = ReadType(reader, script, assemblies);
            return rank == 1 ? element.MakeArrayType() : element.MakeArrayType(rank);
        }
        if (kind == '<')
        {
            Type definition = ReadType(reader, script, assemblies);
            Type[] arguments = new Type[reader.ReadByte()];
            for (int i = 0; i < arguments.Length; i++)
                arguments[i] = ReadType(reader, script, assemblies);
            return definition.MakeGenericType(arguments);
        }
        Assembly assembly = script;
        if (kind == '.')
        {
            string name = reader.ReadString();
            if (!assemblies.TryGetValue(name, out assembly))
                throw new ScriptMemoryException("no assembly " + name);
        }
        string full = reader.ReadString();
        return assembly.GetType(full) ?? throw new ScriptMemoryException("no type " + full);
    }

    // ---------------------------------------------------------------- statics

    /// <summary>The script's static fields. The compiler's own caches of lambdas fill again by themselves.</summary>
    private static IEnumerable<FieldInfo> Statics(Assembly script)
    {
        foreach (Type type in script.GetTypes().OrderBy(type => type.FullName))
        {
            if (type.IsEnum || type.IsDefined(typeof(CompilerGeneratedAttribute), false))
                continue;
            foreach (FieldInfo field in type.GetFields(DeclaredStatic).OrderBy(x => x.Name))
            {
                if (field.IsLiteral)
                    continue;
                if (type.ContainsGenericParameters)
                    throw new ScriptMemoryException("a static field in the generic " + type.Name);
                yield return field;
            }
        }
    }

    // ================================================================ writing

    public static byte[] Encode(MyProgrammableBlock block, MyGridProgram program) =>
        new Encoder(block, program).Run();

    private sealed class Encoder
    {
        private readonly MyProgrammableBlock block;
        private readonly MyGridProgram program;
        private readonly Assembly script;
        private readonly MyIntergridCommunicationContext context;
        private readonly Layouts layouts = new Layouts();
        private readonly Dictionary<object, int> ids = new Dictionary<object, int>(
            ByReference.Instance
        );
        private readonly List<object> objects = new List<object> { null };
        private readonly List<Action> pending = new List<Action> { null };
        private readonly MemoryStream headStream = new MemoryStream();
        private readonly MemoryStream bodyStream = new MemoryStream();
        private readonly BinaryWriter head;
        private readonly BinaryWriter body;
        private readonly Stopwatch clock = Stopwatch.StartNew();

        public Encoder(MyProgrammableBlock block, MyGridProgram program)
        {
            this.block = block;
            this.program = program;
            script = program.GetType().Assembly;
            context =
                Sandbox.Game.SessionComponents.MyIGCSystemSessionComponent.Static?.GetContextForPB(
                    block.EntityId
                );
            head = new BinaryWriter(headStream, Encoding.UTF8);
            body = new BinaryWriter(bodyStream, Encoding.UTF8);
        }

        public byte[] Run()
        {
            // The objects of read-only statics exist on the other side too: they are filled there, not replaced.
            FieldInfo[] statics = Statics(script).ToArray();
            foreach (FieldInfo field in statics)
                if (field.IsInitOnly && !field.FieldType.IsValueType)
                    AddStatic(field);
            Id(program);
            // A script may put its own method in Echo.
            body.Write(Id(program.Echo));
            foreach (FieldInfo field in statics)
                if (!field.IsInitOnly)
                    Value(field.FieldType, field.GetValue(null));
            BroadcastListener[] listeners =
                context?.m_broadcastListeners?.ToArray() ?? Array.Empty<BroadcastListener>();
            body.Write(listeners.Length);
            foreach (BroadcastListener listener in listeners)
            {
                body.Write(Id(listener));
                body.Write(listener.IsActive);
                Callback(listener);
            }
            body.Write(context != null);
            if (context != null)
                Callback(context.UnicastListener);

            for (int i = 1; i < pending.Count; i++)
            {
                pending[i]?.Invoke();
                if (
                    objects.Count > MaxObjects
                    || headStream.Length + bodyStream.Length > MaxBytes
                    || (i & 255) == 0 && clock.ElapsedMilliseconds > MaxMilliseconds
                )
                    throw new ScriptMemoryException(
                        objects.Count
                            + " objects, "
                            + (headStream.Length + bodyStream.Length)
                            + " bytes, "
                            + clock.ElapsedMilliseconds
                            + " ms: too much"
                    );
            }

            var result = new MemoryStream();
            var writer = new BinaryWriter(result, Encoding.UTF8);
            Unwrap(program.Me, out bool proxied);
            writer.Write(Version);
            writer.Write(proxied);
            writer.Write(objects.Count);
            writer.Write((int)headStream.Length);
            headStream.WriteTo(result);
            bodyStream.WriteTo(result);
            return result.ToArray();
        }

        private void Callback(MyMessageListener listener)
        {
            body.Write(listener.m_callback != null);
            if (listener.m_callback != null)
                body.Write(listener.m_callback);
        }

        private int Add(object value, Action fill = null)
        {
            ids[value] = objects.Count;
            objects.Add(value);
            pending.Add(fill);
            return objects.Count - 1;
        }

        private void AddStatic(FieldInfo field)
        {
            object value = field.GetValue(null);
            if (value == null || value is string || value is Delegate || ids.ContainsKey(value))
                return;
            Type type = value.GetType();
            Action fill = null;
            if (value is StringBuilder text)
                fill = () => body.Write(text.ToString());
            else if (value is Array { Rank: > 1 })
                throw new ScriptMemoryException("the static array " + field.Name);
            else if (Copies(type, script))
                fill = Filler(value, type);
            Add(value, fill);
            head.Write((byte)Kind.Static);
            WriteType(head, field.DeclaringType, script);
            head.Write(field.Name);
            WriteType(head, type, script);
            head.Write(value is Array { Rank: 1 } array ? array.Length : -1);
            head.Write(fill != null);
        }

        private Action Filler(object value, Type type)
        {
            if (HashBase(type) is { } hash)
                return () => Hash(value, type, hash);
            if (value is Array array)
                return () => Elements(array);
            return () => Fields(value, type);
        }

        private int Id(object value)
        {
            if (value == null)
                return 0;
            if (ids.TryGetValue(value, out int known))
                return known;
            if (ReferenceEquals(value, program))
            {
                head.Write((byte)Kind.Program);
                return Add(value, () => Fields(program, program.GetType()));
            }
            object game = Unwrap(value, out bool proxied);
            Type type = game.GetType();
            switch (game)
            {
                case string text:
                    head.Write((byte)Kind.Text);
                    head.Write(text);
                    return Add(value);
                case Delegate call:
                    return DelegateId(call);
                case StringBuilder text:
                    head.Write((byte)Kind.Builder);
                    head.Write(text.ToString());
                    return Add(value);
                case Regex regex:
                    head.Write((byte)Kind.Regex);
                    head.Write(regex.ToString());
                    head.Write((int)regex.Options);
                    head.Write(regex.MatchTimeout.Ticks);
                    return Add(value);
                case Type named:
                    head.Write((byte)Kind.Type);
                    WriteType(head, named, script);
                    return Add(value);
                case CultureInfo culture:
                    head.Write((byte)Kind.Culture);
                    head.Write(culture.Name);
                    return Add(value);
            }
            foreach ((string name, object comparer) in Comparers.Select(x => (x.Key, x.Value)))
                if (ReferenceEquals(comparer, game))
                {
                    head.Write((byte)Kind.Comparer);
                    head.Write(name);
                    return Add(value);
                }
            if (GameObject(game, type, proxied))
                return Add(value);
            if (IsPlain(type))
            {
                head.Write((byte)Kind.Plain);
                WriteType(head, type, script);
                Plain(head, type, value);
                return Add(value);
            }
            if (!Copies(type, script))
                throw new ScriptMemoryException("an object of " + type.FullName);
            if (type.IsValueType)
            {
                head.Write((byte)Kind.Box);
                WriteType(head, type, script);
                return Add(value, () => Struct(type, value));
            }
            if (value is Array array)
            {
                head.Write((byte)Kind.Array);
                WriteType(head, type.GetElementType(), script);
                head.Write((byte)array.Rank);
                for (int i = 0; i < array.Rank; i++)
                {
                    if (array.GetLowerBound(i) != 0)
                        throw new ScriptMemoryException("an array that starts past 0");
                    head.Write(array.GetLength(i));
                }
                return Add(value, () => Elements(array));
            }
            head.Write((byte)(HashBase(type) != null ? Kind.Hash : Kind.Object));
            WriteType(head, type, script);
            return Add(value, Filler(value, type));
        }

        private int DelegateId(Delegate call)
        {
            if (call.Target == block && call.Method.Name == "EchoTextToDetailInfo")
            {
                head.Write((byte)Kind.Echo);
                return Add(call);
            }
            Delegate[] calls = call.GetInvocationList();
            // The targets first: a delegate is made in one piece, when what it calls exists.
            int[] targets = calls.Select(item => Id(item.Target)).ToArray();
            head.Write((byte)Kind.Delegate);
            WriteType(head, call.GetType(), script);
            head.Write(calls.Length);
            for (int i = 0; i < calls.Length; i++)
            {
                MethodInfo method = calls[i].Method;
                if (method.DeclaringType == null)
                    throw new ScriptMemoryException("a call to a dynamic method");
                head.Write(targets[i]);
                WriteType(head, method.DeclaringType, script);
                head.Write(method.Name);
                head.Write(Signature(method));
                Type[] arguments = method.IsGenericMethod
                    ? method.GetGenericArguments()
                    : Type.EmptyTypes;
                head.Write((byte)arguments.Length);
                foreach (Type argument in arguments)
                    WriteType(head, argument, script);
            }
            return Add(call);
        }

        /// <summary>Writes the head of an object that belongs to the game. False: it isn't one.</summary>
        private bool GameObject(object game, Type type, bool proxied)
        {
            void Named(Kind kind)
            {
                head.Write((byte)kind);
                head.Write(proxied);
            }
            void Gone() => head.Write((byte)Kind.Missing);

            if (ReferenceEquals(game, block.m_runtime))
                head.Write((byte)Kind.Runtime);
            else if (game is IMyGridProgramWorldInfo)
                head.Write((byte)Kind.World);
            else if (ReferenceEquals(game, block.m_terminalWrapper))
                head.Write((byte)Kind.Terminal);
            else if (game is MyIntergridCommunicationContext igc)
            {
                if (igc != context)
                    throw new ScriptMemoryException("another block's message system");
                head.Write((byte)Kind.Igc);
            }
            else if (game is MyMessageListener listener)
            {
                if (listener.Context != context)
                    Gone();
                else if (listener is BroadcastListener broadcast)
                {
                    Named(Kind.Broadcast);
                    head.Write(broadcast.Tag);
                }
                else
                    Named(Kind.Unicast);
            }
            else if (game is MyEntity entity)
            {
                if (entity.Closed || entity.MarkedForClose)
                    Gone();
                else
                {
                    Named(Kind.Entity);
                    head.Write(entity.EntityId);
                }
            }
            else if (game is MySlimBlock slim)
            {
                if (slim.CubeGrid?.GetCubeBlock(slim.Position) != slim)
                    Gone();
                else
                {
                    Named(Kind.Slim);
                    head.Write(slim.CubeGrid.EntityId);
                    head.Write(slim.Position.X);
                    head.Write(slim.Position.Y);
                    head.Write(slim.Position.Z);
                }
            }
            else if (game is MyInventory inventory)
            {
                MyEntity owner = inventory.Owner;
                int index = -1;
                for (int i = 0; owner is { Closed: false } && i < owner.InventoryCount; i++)
                    if (owner.GetInventory(i) == inventory)
                        index = i;
                if (index < 0)
                    Gone();
                else
                {
                    Named(Kind.Inventory);
                    head.Write(owner.EntityId);
                    head.Write(index);
                }
            }
            else if (game is MyTextPanelComponent panel)
            {
                var owner = panel.m_block as IMyTextSurfaceProvider;
                int index = -1;
                for (
                    int i = 0;
                    panel.m_block is { Closed: false } && owner != null && i < owner.SurfaceCount;
                    i++
                )
                    if (ReferenceEquals(owner.GetSurface(i), panel))
                        index = i;
                if (index < 0)
                    Gone();
                else
                {
                    Named(Kind.Surface);
                    head.Write(panel.m_block.EntityId);
                    head.Write(index);
                }
            }
            else if (game is MyEntityComponentBase component)
            {
                if (component.Entity is not MyEntity { Closed: false } owner)
                    Gone();
                else
                {
                    Named(Kind.Component);
                    head.Write(owner.EntityId);
                    WriteType(head, type, script);
                }
            }
            else if (game is MyBlockGroup group)
            {
                Named(Kind.Group);
                head.Write(group.Name.ToString());
            }
            else if (game is ITerminalAction || game is ITerminalProperty)
            {
                bool action = game is ITerminalAction;
                string id = action ? ((ITerminalAction)game).Id : ((ITerminalProperty)game).Id;
                Type owner = null;
                for (Type at = type; at != null && owner == null; at = at.BaseType)
                    owner = at.GetGenericArguments()
                        .FirstOrDefault(x => typeof(MyTerminalBlock).IsAssignableFrom(x));
                if (owner == null || ActionOrProperty(owner, id, action) != game)
                    throw new ScriptMemoryException("the terminal control " + id);
                Named(action ? Kind.Action : Kind.Property);
                WriteType(head, owner, script);
                head.Write(id);
            }
            else
                return false;
            return true;
        }

        private void Fields(object value, Type type)
        {
            foreach (FieldInfo field in layouts.Of(type))
                Value(field.FieldType, field.GetValue(value));
        }

        private void Elements(Array array)
        {
            Type element = array.GetType().GetElementType();
            if (element.IsPrimitive && element != typeof(IntPtr) && element != typeof(UIntPtr))
            {
                byte[] bytes = new byte[Buffer.ByteLength(array)];
                Buffer.BlockCopy(array, 0, bytes, 0, bytes.Length);
                body.Write(bytes);
                return;
            }
            foreach (object item in array)
                Value(element, item);
        }

        private void Hash(object value, Type type, Type hash)
        {
            object comparer = hash.GetProperty("Comparer").GetValue(value);
            Type key = hash.GetGenericArguments()[0];
            object standard = typeof(EqualityComparer<>)
                .MakeGenericType(key)
                .GetProperty("Default")
                .GetValue(null);
            body.Write(Id(Equals(comparer, standard) ? null : comparer));
            // A script's own subclass may have fields of its own.
            foreach (FieldInfo field in OwnFields(type, hash))
                Value(field.FieldType, field.GetValue(value));
            bool dictionary = hash.GetGenericTypeDefinition() == typeof(Dictionary<,>);
            Type item = dictionary ? hash.GetGenericArguments()[1] : null;
            if (dictionary)
            {
                body.Write(((ICollection)value).Count);
                IDictionaryEnumerator at = ((IDictionary)value).GetEnumerator();
                while (at.MoveNext())
                {
                    Value(key, at.Key);
                    Value(item, at.Value);
                }
            }
            else
            {
                object[] items = ((IEnumerable)value).Cast<object>().ToArray();
                body.Write(items.Length);
                foreach (object entry in items)
                    Value(key, entry);
            }
        }

        private void Value(Type type, object value)
        {
            if (!type.IsValueType)
            {
                body.Write(Id(value));
                return;
            }
            if (Nullable.GetUnderlyingType(type) is { } inner)
            {
                body.Write(value != null);
                if (value != null)
                    Value(inner, value);
                return;
            }
            Struct(type, value);
        }

        private void Struct(Type type, object value)
        {
            if (IsPlain(type))
                Plain(body, type, value);
            else if (value is MyStringId text)
                body.Write(text.String ?? "");
            else if (value is MyStringHash hash)
            {
                body.Write((int)hash);
                body.Write(hash.String ?? "");
            }
            else if (value is MyObjectBuilderType builder)
                body.Write(builder.IsNull ? "" : builder.ToString());
            else if (IsHashEnumerator(type))
                Enumerator(type, value);
            else
                Fields(value, type);
        }

        /// <summary>The walked container is refilled without gaps: the slot becomes the count of entries before it, and
        /// the version the one the refill sets.</summary>
        private void Enumerator(Type type, object value)
        {
            FieldInfo[] fields = layouts.Of(type);
            FieldInfo owner = fields.First(field => HashBase(field.FieldType) != null);
            object container = owner.GetValue(value);
            int index = 0,
                version = 0;
            if (container != null)
            {
                Type hash = HashBase(container.GetType());
                int slot = (int)Private(type, "index").GetValue(value);
                var entries = (Array)Private(hash, "entries").GetValue(container);
                int used = (int)Private(hash, "count").GetValue(container);
                FieldInfo next = null;
                for (int i = 0; entries != null && i < Math.Min(slot, used); i++)
                {
                    object entry = entries.GetValue(i);
                    next ??= entry.GetType().GetField("next") ?? entry.GetType().GetField("Next");
                    if ((int)next.GetValue(entry) >= -1)
                        index++;
                }
                bool current = Equals(
                    Private(type, "version").GetValue(value),
                    Private(hash, "version").GetValue(container)
                );
                version = current ? Generation : -1;
                // Past the end the game's own index is one past the last slot.
                if (slot > used)
                    index++;
            }
            foreach (FieldInfo field in fields)
                Value(
                    field.FieldType,
                    field.Name.TrimStart('_') switch
                    {
                        "index" => index,
                        "version" => version,
                        _ => field.GetValue(value),
                    }
                );
        }
    }

    /// <summary>The version every refilled hash container gets, for the enumerators that walk it.</summary>
    private const int Generation = 1;

    private static IEnumerable<FieldInfo> OwnFields(Type type, Type until)
    {
        for (Type at = type; at != null && at != until; at = at.BaseType)
            foreach (FieldInfo field in at.GetFields(Declared).OrderBy(field => field.Name))
                yield return field;
    }

    private static string Signature(MethodInfo method) =>
        string.Join(
            ",",
            method.GetParameters().Select(parameter => parameter.ParameterType.ToString())
        )
        + ">"
        + method.ReturnType;

    private static void Plain(BinaryWriter writer, Type type, object value)
    {
        if (type.IsEnum)
            type = Enum.GetUnderlyingType(type);
        switch (Type.GetTypeCode(type))
        {
            case TypeCode.Boolean:
                writer.Write((bool)value);
                break;
            case TypeCode.Char:
                writer.Write((ushort)(char)value);
                break;
            case TypeCode.SByte:
                writer.Write((sbyte)value);
                break;
            case TypeCode.Byte:
                writer.Write((byte)value);
                break;
            case TypeCode.Int16:
                writer.Write((short)value);
                break;
            case TypeCode.UInt16:
                writer.Write((ushort)value);
                break;
            case TypeCode.Int32:
                writer.Write((int)value);
                break;
            case TypeCode.UInt32:
                writer.Write((uint)value);
                break;
            case TypeCode.Int64:
                writer.Write((long)value);
                break;
            case TypeCode.UInt64:
                writer.Write((ulong)value);
                break;
            case TypeCode.Single:
                writer.Write((float)value);
                break;
            case TypeCode.Double:
                writer.Write((double)value);
                break;
            case TypeCode.Decimal:
                writer.Write((decimal)value);
                break;
            default:
                throw new ScriptMemoryException("a value of " + type.FullName);
        }
    }

    private static object Plain(BinaryReader reader, Type type)
    {
        Type under = type.IsEnum ? Enum.GetUnderlyingType(type) : type;
        object value = Type.GetTypeCode(under) switch
        {
            TypeCode.Boolean => reader.ReadBoolean(),
            TypeCode.Char => (char)reader.ReadUInt16(),
            TypeCode.SByte => reader.ReadSByte(),
            TypeCode.Byte => reader.ReadByte(),
            TypeCode.Int16 => reader.ReadInt16(),
            TypeCode.UInt16 => reader.ReadUInt16(),
            TypeCode.Int32 => reader.ReadInt32(),
            TypeCode.UInt32 => reader.ReadUInt32(),
            TypeCode.Int64 => reader.ReadInt64(),
            TypeCode.UInt64 => reader.ReadUInt64(),
            TypeCode.Single => reader.ReadSingle(),
            TypeCode.Double => reader.ReadDouble(),
            TypeCode.Decimal => reader.ReadDecimal(),
            _ => throw new ScriptMemoryException("a value of " + type.FullName),
        };
        return type.IsEnum ? Enum.ToObject(type, value) : value;
    }

    // ================================================================ reading

    /// <summary>
    /// Fills <paramref name="program"/>, which the game made without running its constructor and gave its Me, Runtime,
    /// Echo and message system. Runs where the constructor would. Throws when anything doesn't fit; the instance is
    /// then blank again, for its constructor.
    /// </summary>
    public static void Decode(MyProgrammableBlock block, MyGridProgram program, byte[] data)
    {
        try
        {
            // The objects of read-only statics are filled where they are. A run that would fail halfway must not
            // touch them, as the constructor then runs on them.
            if (Statics(program.GetType().Assembly).Any(field => field.IsInitOnly))
                new Decoder(block, program, data, rehearsal: true).Run();
            new Decoder(block, program, data, rehearsal: false).Run();
        }
        catch
        {
            foreach (FieldInfo field in FieldsOf(program.GetType()))
                field.SetValue(
                    program,
                    field.FieldType.IsValueType ? Activator.CreateInstance(field.FieldType) : null
                );
            throw;
        }
    }

    private sealed class Decoder
    {
        private readonly MyProgrammableBlock block;
        private readonly MyGridProgram program;
        private readonly Assembly script;
        private readonly BinaryReader reader;
        private readonly Func<object, object> wrap;
        private readonly bool rehearsal;
        private readonly Layouts layouts = new Layouts();
        private readonly Dictionary<string, Assembly> assemblies =
            new Dictionary<string, Assembly>();
        private bool sourceProxied;
        private object[] objects;
        private bool[] missing;
        private readonly List<(int Id, Action Fill)> bodies = new List<(int, Action)>();
        private readonly List<Action> hashes = new List<Action>();
        private readonly HashSet<object> gaps = new HashSet<object>(ByReference.Instance);

        public Decoder(
            MyProgrammableBlock block,
            MyGridProgram program,
            byte[] data,
            bool rehearsal
        )
        {
            this.rehearsal = rehearsal;
            this.block = block;
            this.program = program;
            script = program.GetType().Assembly;
            reader = new BinaryReader(new MemoryStream(data), Encoding.UTF8);
            wrap = Wrapper(program.Me);
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (!assembly.IsDynamic && assembly.GetName().Name is { } name)
                    assemblies[name] = assembly;
        }

        public void Run()
        {
            if (reader.ReadByte() != Version)
                throw new ScriptMemoryException("another format");
            sourceProxied = reader.ReadBoolean();
            objects = new object[reader.ReadInt32()];
            missing = new bool[objects.Length];
            reader.ReadInt32();
            for (int id = 1; id < objects.Length; id++)
                Head(id);

            FieldInfo[] statics = Statics(script).Where(field => !field.IsInitOnly).ToArray();
            var echo = (Action<string>)objects[reader.ReadInt32()];
            object[] values = statics.Select(field => Value(field.FieldType)).ToArray();
            for (int count = reader.ReadInt32(); count > 0; count--)
            {
                var listener = Unwrapped(reader.ReadInt32()) as BroadcastListener;
                bool active = reader.ReadBoolean();
                string callback = reader.ReadBoolean() ? reader.ReadString() : null;
                if (listener == null)
                    continue;
                if (callback != null)
                    listener.SetMessageCallback(callback);
                if (!active)
                    ((IMyIntergridCommunicationSystem)listener.Context).DisableBroadcastListener(
                        listener
                    );
            }
            if (reader.ReadBoolean())
            {
                string callback = reader.ReadBoolean() ? reader.ReadString() : null;
                if (callback != null)
                    program.IGC.UnicastListener.SetMessageCallback(callback);
            }

            foreach ((_, Action fill) in bodies)
                fill();
            // The last first: what is found inside a container comes after it.
            for (int i = hashes.Count - 1; i >= 0; i--)
                hashes[i]();
            foreach (object value in objects)
                if (value != null && ListBase(value.GetType()) is { } list)
                    Compact(value, list);
            if (rehearsal)
                return;
            program.Echo = echo ?? program.Echo;
            for (int i = 0; i < statics.Length; i++)
                statics[i].SetValue(null, values[i]);
        }

        private object Unwrapped(int id) => objects[id] == null ? null : Unwrap(objects[id], out _);

        private Type TypeName() => ReadType(reader, script, assemblies);

        private Type CopiedType()
        {
            Type type = TypeName();
            return Copies(type, script)
                ? type
                : throw new ScriptMemoryException("an object of " + type.FullName);
        }

        /// <summary>A game object as the script knows it: proxied when it was, or when only this node proxies.</summary>
        private object Game(object value, bool proxied) =>
            value != null && wrap != null && (proxied || !sourceProxied) ? wrap(value) : value;

        private void Head(int id)
        {
            Kind kind = (Kind)reader.ReadByte();
            object value;
            switch (kind)
            {
                case Kind.Missing:
                    value = null;
                    break;
                case Kind.Text:
                    value = reader.ReadString();
                    break;
                case Kind.Builder:
                    value = new StringBuilder(reader.ReadString());
                    break;
                case Kind.Regex:
                    value = new Regex(
                        reader.ReadString(),
                        (RegexOptions)reader.ReadInt32(),
                        TimeSpan.FromTicks(reader.ReadInt64())
                    );
                    break;
                case Kind.Type:
                    value = TypeName();
                    break;
                case Kind.Culture:
                    value = CultureInfo.GetCultureInfo(reader.ReadString());
                    break;
                case Kind.Comparer:
                    value = Comparers[reader.ReadString()];
                    break;
                case Kind.Plain:
                    value = Plain(reader, TypeName());
                    break;
                case Kind.Delegate:
                    value = Call();
                    break;
                case Kind.Array:
                {
                    Type element = TypeName();
                    int[] lengths = new int[reader.ReadByte()];
                    for (int i = 0; i < lengths.Length; i++)
                        lengths[i] = reader.ReadInt32();
                    if (lengths.Aggregate(1L, (all, length) => all * length) > MaxBytes)
                        throw new ScriptMemoryException("an array too large");
                    Array array = Array.CreateInstance(element, lengths);
                    value = array;
                    bodies.Add((id, () => Elements(array)));
                    break;
                }
                case Kind.Box:
                case Kind.Object:
                case Kind.Hash:
                {
                    Type type = CopiedType();
                    value = FormatterServices.GetUninitializedObject(type);
                    AddBody(id, value, type);
                    break;
                }
                case Kind.Static:
                {
                    Type type = TypeName();
                    string name = reader.ReadString();
                    FieldInfo field =
                        type.GetField(name, DeclaredStatic)
                        ?? throw new ScriptMemoryException("no static field " + name);
                    value =
                        field.GetValue(null)
                        ?? throw new ScriptMemoryException("the static field " + name + " is null");
                    Type kept = TypeName();
                    int length = reader.ReadInt32();
                    if (kept != value.GetType() || length >= 0 && ((Array)value).Length != length)
                        throw new ScriptMemoryException("the static field " + name + " differs");
                    bool filled = reader.ReadBoolean();
                    if (filled && rehearsal)
                        value =
                            length >= 0 ? Array.CreateInstance(kept.GetElementType(), length)
                            : value is StringBuilder ? new StringBuilder()
                            : FormatterServices.GetUninitializedObject(kept);
                    if (filled)
                        AddBody(id, value, value.GetType());
                    break;
                }
                case Kind.Program:
                    value = program;
                    bodies.Add((id, () => Fields(program, program.GetType())));
                    break;
                case Kind.Runtime:
                    value = program.Runtime;
                    break;
                case Kind.World:
                    value = program.World;
                    break;
                case Kind.Echo:
                    value = program.Echo;
                    break;
                case Kind.Igc:
                    value = program.IGC;
                    break;
                case Kind.Terminal:
                    value = program.GridTerminalSystem;
                    break;
                default:
                    value = Game(GameObject(kind, out bool proxied), proxied);
                    break;
            }
            objects[id] = value;
            missing[id] = value == null;
        }

        private void AddBody(int id, object value, Type type)
        {
            if (value is StringBuilder text)
                bodies.Add((id, () => text.Clear().Append(reader.ReadString())));
            else if (value is Array array)
                bodies.Add((id, () => Elements(array)));
            else if (HashBase(type) is { } hash)
                bodies.Add((id, () => Hash(value, type, hash)));
            else if (type.IsValueType)
                bodies.Add((id, () => StructInto(value, type)));
            else
                bodies.Add((id, () => Fields(value, type)));
        }

        private object GameObject(Kind kind, out bool proxied)
        {
            proxied = reader.ReadBoolean();
            MyEntity Entity(long id) =>
                MyEntities.TryGetEntityById(id, out MyEntity entity) && !entity.MarkedForClose
                    ? entity
                    : null;
            switch (kind)
            {
                case Kind.Entity:
                    return Entity(reader.ReadInt64());
                case Kind.Slim:
                {
                    var grid = Entity(reader.ReadInt64()) as MyCubeGrid;
                    var at = new Vector3I(
                        reader.ReadInt32(),
                        reader.ReadInt32(),
                        reader.ReadInt32()
                    );
                    return grid?.GetCubeBlock(at);
                }
                case Kind.Inventory:
                {
                    MyEntity owner = Entity(reader.ReadInt64());
                    int index = reader.ReadInt32();
                    return owner != null && index < owner.InventoryCount
                        ? owner.GetInventory(index)
                        : null;
                }
                case Kind.Surface:
                {
                    var owner = Entity(reader.ReadInt64()) as IMyTextSurfaceProvider;
                    int index = reader.ReadInt32();
                    return owner != null && index < owner.SurfaceCount
                        ? owner.GetSurface(index)
                        : null;
                }
                case Kind.Component:
                {
                    MyEntity owner = Entity(reader.ReadInt64());
                    Type type = TypeName();
                    return (owner?.Components as IEnumerable)
                        ?.Cast<object>()
                        .FirstOrDefault(item => item.GetType() == type);
                }
                case Kind.Group:
                {
                    string name = reader.ReadString();
                    object group = program.GridTerminalSystem.GetBlockGroupWithName(name);
                    return group == null ? null : Unwrap(group, out _);
                }
                case Kind.Action:
                case Kind.Property:
                {
                    Type type = TypeName();
                    return ActionOrProperty(type, reader.ReadString(), kind == Kind.Action);
                }
                case Kind.Broadcast:
                    return Unwrap(
                        program.IGC.RegisterBroadcastListener(reader.ReadString()),
                        out _
                    );
                case Kind.Unicast:
                    return Unwrap(program.IGC.UnicastListener, out _);
                default:
                    throw new ScriptMemoryException("an unknown kind " + kind);
            }
        }

        private Delegate Call()
        {
            Type type = TypeName();
            Delegate result = null;
            for (int count = reader.ReadInt32(); count > 0; count--)
            {
                int target = reader.ReadInt32();
                Type owner = TypeName();
                string name = reader.ReadString();
                string signature = reader.ReadString();
                Type[] arguments = new Type[reader.ReadByte()];
                for (int i = 0; i < arguments.Length; i++)
                    arguments[i] = TypeName();
                MethodInfo method = owner
                    .GetMethods(Declared | BindingFlags.Static)
                    .Where(item =>
                        item.Name == name
                        && (item.IsGenericMethodDefinition ? item.GetGenericArguments().Length : 0)
                            == arguments.Length
                    )
                    .Select(item =>
                        arguments.Length == 0 ? item : item.MakeGenericMethod(arguments)
                    )
                    .FirstOrDefault(item => Signature(item) == signature);
                if (method == null)
                    throw new ScriptMemoryException("no method " + owner.Name + "." + name);
                if (target != 0 && objects[target] == null)
                    continue;
                result = Delegate.Combine(
                    result,
                    Delegate.CreateDelegate(type, target == 0 ? null : objects[target], method)
                );
            }
            return result;
        }

        private void Fields(object value, Type type)
        {
            foreach (FieldInfo field in layouts.Of(type))
                field.SetValue(value, Value(field.FieldType));
        }

        private void StructInto(object box, Type type)
        {
            object value = Struct(type);
            foreach (FieldInfo field in layouts.Of(type))
                field.SetValue(box, field.GetValue(value));
        }

        private void Elements(Array array)
        {
            Type element = array.GetType().GetElementType();
            if (element.IsPrimitive && element != typeof(IntPtr) && element != typeof(UIntPtr))
            {
                byte[] bytes = reader.ReadBytes(Buffer.ByteLength(array));
                Buffer.BlockCopy(bytes, 0, array, 0, bytes.Length);
                return;
            }
            int[] at = new int[array.Rank];
            for (int n = 0; n < array.Length; n++)
            {
                bool gone = false;
                object item = element.IsValueType ? Value(element) : Reference(out gone);
                if (item != null)
                    array.SetValue(item, at);
                if (gone)
                    gaps.Add(array);
                for (int i = at.Length - 1; i >= 0 && ++at[i] == array.GetLength(i); i--)
                    at[i] = 0;
            }
        }

        private object Reference(out bool gone)
        {
            int id = reader.ReadInt32();
            gone = missing[id];
            return objects[id];
        }

        private void Hash(object value, Type type, Type hash)
        {
            object comparer = objects[reader.ReadInt32()];
            foreach (FieldInfo field in OwnFields(type, hash))
                field.SetValue(value, Value(field.FieldType));
            Type[] arguments = hash.GetGenericArguments();
            bool dictionary = arguments.Length == 2;
            int count = reader.ReadInt32();
            var entries = new List<(object Key, object Item)>(Math.Min(count, MaxObjects));
            for (int i = 0; i < count; i++)
            {
                bool gone = false,
                    lost = false;
                object key = arguments[0].IsValueType ? Value(arguments[0]) : Reference(out gone);
                object item = null;
                if (dictionary)
                    item = arguments[1].IsValueType ? Value(arguments[1]) : Reference(out lost);
                if (!gone && !lost)
                    entries.Add((key, item));
            }
            hashes.Add(() =>
            {
                // The container's own constructor, on the object that has its place in the graph already.
                hash.GetConstructor(
                        new[] { typeof(IEqualityComparer<>).MakeGenericType(arguments[0]) }
                    )
                    .Invoke(value, new[] { comparer });
                typeof(Decoder)
                    .GetMethod(
                        dictionary ? nameof(FillDictionary) : nameof(FillSet),
                        BindingFlags.NonPublic | BindingFlags.Static
                    )
                    .MakeGenericMethod(arguments)
                    .Invoke(null, new[] { value, entries });
                Private(hash, "version").SetValue(value, Generation);
            });
        }

        private static void FillDictionary<TKey, TItem>(
            Dictionary<TKey, TItem> into,
            List<(object Key, object Item)> entries
        )
        {
            into.Clear();
            foreach ((object key, object item) in entries)
                into[(TKey)key] = (TItem)item;
        }

        private static void FillSet<TKey>(
            HashSet<TKey> into,
            List<(object Key, object Item)> entries
        )
        {
            into.Clear();
            foreach ((object key, _) in entries)
                into.Add((TKey)key);
        }

        /// <summary>Takes the places of lost blocks out of a list.</summary>
        private void Compact(object value, Type list)
        {
            FieldInfo itemsField = Private(list, "items");
            var items = (Array)itemsField.GetValue(value);
            if (items == null || !gaps.Contains(items))
                return;
            FieldInfo sizeField = Private(list, "size");
            int size = (int)sizeField.GetValue(value);
            Array kept = Array.CreateInstance(items.GetType().GetElementType(), items.Length);
            int at = 0;
            for (int i = 0; i < size; i++)
                if (items.GetValue(i) is { } item)
                    kept.SetValue(item, at++);
            itemsField.SetValue(value, kept);
            sizeField.SetValue(value, at);
        }

        private object Value(Type type)
        {
            if (!type.IsValueType)
                return Reference(out _);
            if (Nullable.GetUnderlyingType(type) is { } inner)
                return reader.ReadBoolean() ? Value(inner) : null;
            return Struct(type);
        }

        private object Struct(Type type)
        {
            if (IsPlain(type))
                return Plain(reader, type);
            if (type == typeof(MyStringId))
                return MyStringId.GetOrCompute(reader.ReadString());
            if (type == typeof(MyStringHash))
            {
                int hash = reader.ReadInt32();
                string text = reader.ReadString();
                return text.Length > 0 ? MyStringHash.GetOrCompute(text) : new MyStringHash(hash);
            }
            if (type == typeof(MyObjectBuilderType))
            {
                string name = reader.ReadString();
                return name.Length == 0
                    ? MyObjectBuilderType.Invalid
                    : MyObjectBuilderType.Parse(name);
            }
            object value = FormatterServices.GetUninitializedObject(type);
            Fields(value, type);
            return value;
        }
    }
}
