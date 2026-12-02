using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;

namespace ModDiffProbe;

/// <summary>
/// Records what any Workshop mod did to a dedicated server, with no knowledge of the mod: which
/// scripts compiled, a hash of every definition, the entity census, mod message channels, and the
/// terminal values, mod storage and game logic of probe grids built from the mod's own blocks.
/// The runner writes command files into <c>&lt;user data&gt;/ModDiffProbe/cmd</c> and reads the
/// JSON answers from <c>.../out</c>; each command name is used once.
/// </summary>
public sealed class Plugin : IPlugin
{
    private const string GridPrefix = "moddiff-";
    private const int MaxProbeBlocks = 16;
    private static readonly ConcurrentDictionary<string, int> Sends = new();
    private static readonly ConcurrentDictionary<ushort, int> Handlers = new();
    private readonly Harmony harmony = new("cometworks.cluster-test.mod-diff-probe");
    private readonly HashSet<string> done = new();
    private string root;
    private int frame;
    private int readyFrame = -1;

    public void Init(object gameInstance)
    {
        var type = typeof(MyModAPIHelper.MyMultiplayer);
        foreach (
            var name in new[] { "SendMessageToServer", "SendMessageToOthers", "SendMessageTo" }
        )
            harmony.Patch(
                AccessTools.Method(type, name),
                prefix: new HarmonyMethod(typeof(Plugin), nameof(CountSend))
            );
        harmony.Patch(
            AccessTools.Method(type, "RegisterSecureMessageHandler"),
            prefix: new HarmonyMethod(typeof(Plugin), nameof(CountHandler))
        );
    }

    private static void CountSend(MethodBase __originalMethod, ushort id) =>
        Sends.AddOrUpdate(__originalMethod.Name + ":" + id, 1, (_, n) => n + 1);

    private static void CountHandler(ushort id) => Handlers.AddOrUpdate(id, 1, (_, n) => n + 1);

    public void Update()
    {
        frame++;
        if (MySession.Static?.Ready != true)
            return;
        if (readyFrame < 0)
        {
            readyFrame = frame;
            root = Path.Combine(MyFileSystem.UserDataPath, "ModDiffProbe");
            Directory.CreateDirectory(Path.Combine(root, "cmd"));
            Directory.CreateDirectory(Path.Combine(root, "out"));
        }
        // Load facts once scripts had a few seconds for LoadData/BeforeStart and first updates.
        if (frame - readyFrame == 300)
            Answer("load", Load);
        if (frame % 30 != 0)
            return;
        foreach (var file in Directory.GetFiles(Path.Combine(root, "cmd"), "*.txt"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!done.Add(name))
                continue;
            var verb = name.Split('-')[0];
            Func<object> action = verb switch
            {
                "census" => Census,
                "spawn" => Spawn,
                "state" => State,
                _ => () => new { error = "unknown command" },
            };
            Answer(name, action);
        }
    }

    private void Answer(string name, Func<object> action)
    {
        object result;
        try
        {
            result = action();
        }
        catch (Exception e)
        {
            result = new { error = e.GetType().Name + ": " + e.Message };
        }
        var path = Path.Combine(root, "out", name + ".json");
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(result));
        File.Move(path + ".new", path, true);
        MyLog.Default.WriteLineAndConsole($"mod_diff_probe {name} frame={frame - readyFrame}");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes))[..16];

    private static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text ?? ""));

    /// <summary>The same text on every server: this server's data folder becomes a placeholder.</summary>
    private static string Portable(string text) =>
        text.Replace(MyFileSystem.UserDataPath.TrimEnd('/', '\\'), "<data>");

    private static string Owner(MyModContext context) =>
        context == null || context.IsBaseGame ? "base" : context.ModId ?? context.ModName;

    private static object Load()
    {
        var definitions = new SortedDictionary<string, string>();
        var failed = 0;
        foreach (var definition in MyDefinitionManager.Static.GetAllDefinitions())
        {
            try
            {
                using var stream = new MemoryStream();
                MyObjectBuilderSerializerKeen.SerializeXML(stream, definition.GetObjectBuilder());
                definitions[definition.Id.ToString()] =
                    Owner(definition.Context)
                    + " "
                    + Hash(Portable(Encoding.UTF8.GetString(stream.ToArray())));
            }
            catch (Exception)
            {
                failed++;
            }
        }
        var scripts = MyScriptManager.Static.ScriptsPerMod.ToDictionary(
            pair => Owner(pair.Key),
            pair => pair.Value.Count
        );
        var mods = new HashSet<Type>(MyScriptManager.Static.TypeToModMap.Keys);
        var field = AccessTools.Field(typeof(MySession), "m_sessionComponents");
        var components = ((IEnumerable)field.GetValue(MySession.Static))
            .Cast<object>()
            .Select(item => item.GetType().GetProperty("Value")?.GetValue(item)?.GetType())
            .Where(mods.Contains)
            .Select(type => type.FullName)
            .OrderBy(name => name)
            .ToList();
        var errors = MyDefinitionErrors
            .GetErrors()
            .Select(e => Portable($"{e.Severity} {e.ModName}: {e.Message}"))
            .Distinct()
            .OrderBy(text => text)
            .Take(100)
            .ToList();
        return new
        {
            definitions,
            unserializable = failed,
            scripts,
            components,
            errors,
            handlers = Handlers.Keys.Select(id => (int)id).OrderBy(id => id).ToList(),
        };
    }

    private static object Census()
    {
        var types = new SortedDictionary<string, int>();
        var blocks = 0;
        foreach (var entity in MyEntities.GetEntities())
        {
            if (entity.DisplayName?.StartsWith(GridPrefix) == true)
                continue;
            var name = entity.GetType().Name;
            types[name] = types.TryGetValue(name, out var n) ? n + 1 : 1;
            if (entity is MyCubeGrid grid)
                blocks += grid.BlocksCount;
        }
        return new
        {
            types,
            blocks,
            sends = new SortedDictionary<string, int>(Sends),
            handlers = Handlers.Keys.Select(id => (int)id).OrderBy(id => id).ToList(),
        };
    }

    /// <summary>
    /// Block definitions to build probe grids from: the mod's blocks that have mod game logic,
    /// vanilla blocks the mod attaches logic to, the mod's other blocks, then a fixed vanilla set.
    /// </summary>
    private static List<MyCubeBlockDefinition> ProbeBlocks()
    {
        var scripts = MyScriptManager.Static;
        bool HasLogic(MyCubeBlockDefinition d) =>
            scripts.EntityScripts.ContainsKey((Type)d.Id.TypeId)
            || scripts.SubEntityScripts.ContainsKey(
                Tuple.Create((Type)d.Id.TypeId, d.Id.SubtypeName)
            );
        var all = MyDefinitionManager
            .Static.GetAllDefinitions()
            .OfType<MyCubeBlockDefinition>()
            .Where(d => d.Public && !d.IsGeneratedBlock)
            .OrderBy(d => d.Id.ToString())
            .ToList();
        var modded = all.Where(d => d.Context != null && !d.Context.IsBaseGame).ToList();
        var vanillaLogic = all.Where(d => d.Context?.IsBaseGame != false && HasLogic(d))
            .GroupBy(d => d.Id.TypeId)
            .Select(g => g.First());
        var fixedSet = new[]
        {
            "MyObjectBuilder_BatteryBlock/LargeBlockBatteryBlock",
            "MyObjectBuilder_CargoContainer/LargeBlockSmallContainer",
            "MyObjectBuilder_Thrust/LargeBlockSmallThrust",
            "MyObjectBuilder_RemoteControl/LargeBlockRemoteControl",
        };
        var vanillaFixed = all.Where(d => fixedSet.Contains(d.Id.ToString()));
        return modded
            .Where(HasLogic)
            .Concat(vanillaLogic)
            .Concat(modded)
            .Concat(vanillaFixed)
            .Distinct()
            .Take(MaxProbeBlocks)
            .ToList();
    }

    private static object Spawn()
    {
        var spawned = new List<object>();
        var i = 0;
        foreach (var definition in ProbeBlocks())
        {
            var name = GridPrefix + i.ToString("D2");
            var position = new Vector3D(900000 + 100 * i++, 0, 0);
            try
            {
                var block = (MyObjectBuilder_CubeBlock)
                    MyObjectBuilderSerializer.CreateNewObject(definition.Id);
                block.Min = Vector3I.Zero;
                block.BuildPercent = 1;
                block.IntegrityPercent = 1;
                var grid = new MyObjectBuilder_CubeGrid
                {
                    GridSizeEnum = definition.CubeSize,
                    IsStatic = true,
                    DisplayName = name,
                    PersistentFlags =
                        MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
                    PositionAndOrientation = new MyPositionAndOrientation(
                        position,
                        Vector3.Forward,
                        Vector3.Up
                    ),
                };
                grid.CubeBlocks.Add(block);
                MyEntities.RemapObjectBuilder(grid);
                var entity = MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
                spawned.Add(
                    new
                    {
                        name,
                        block = definition.Id.ToString(),
                        id = entity?.EntityId,
                    }
                );
            }
            catch (Exception e)
            {
                spawned.Add(
                    new
                    {
                        name,
                        block = definition.Id.ToString(),
                        error = e.GetType().Name,
                    }
                );
            }
        }
        return new { spawned };
    }

    private static string Value(ITerminalProperty property, IMyTerminalBlock block) =>
        property switch
        {
            ITerminalProperty<bool> p => p.GetValue(block).ToString(),
            ITerminalProperty<float> p => p.GetValue(block).ToString("R"),
            ITerminalProperty<Color> p => p.GetValue(block).PackedValue.ToString(),
            ITerminalProperty<long> p => p.GetValue(block).ToString(),
            ITerminalProperty<StringBuilder> p => Hash(p.GetValue(block)?.ToString()),
            _ => property.TypeName,
        };

    /// <summary>Entity ids differ between servers by design; other content must not.</summary>
    private static readonly System.Text.RegularExpressions.Regex EntityIds = new(@"\d{15,}");

    private static SortedDictionary<string, string> Storage(
        MyModStorageComponentBase storage,
        IDictionary<string, string> previews,
        string prefix
    )
    {
        var values = new SortedDictionary<string, string>();
        if (storage != null)
            foreach (var pair in storage)
            {
                var text = EntityIds.Replace(pair.Value ?? "", "<id>");
                // Length is compared strictly; the hash is reported, as stored timestamps differ.
                values[pair.Key.ToString()] = "len=" + text.Length;
                values["~" + pair.Key] = Hash(text);
                previews[prefix + pair.Key] = text.Length > 300 ? text[..300] : text;
            }
        return values;
    }

    private static List<string> Logic(MyEntity entity)
    {
        var logic = entity.GameLogic;
        IEnumerable<object> parts =
            logic is MyCompositeGameLogicComponent
                ? (
                    (IEnumerable)
                        AccessTools.Field(logic.GetType(), "m_logicComponents").GetValue(logic)
                ).Cast<object>()
                : new object[] { logic };
        return parts
            .Where(part => part != null)
            .Select(part => part.GetType().FullName)
            .OrderBy(name => name)
            .ToList();
    }

    private static object State()
    {
        var grids = new SortedDictionary<string, object>();
        var previews = new SortedDictionary<string, string>();
        foreach (var grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
        {
            if (grid.DisplayName?.StartsWith(GridPrefix) != true)
                continue;
            var blocks = new List<object>();
            foreach (var slim in grid.GetBlocks())
            {
                var fat = slim.FatBlock;
                var values = new SortedDictionary<string, string>();
                if (fat is IMyTerminalBlock terminal)
                {
                    var properties = new List<ITerminalProperty>();
                    terminal.GetProperties(properties);
                    foreach (var property in properties)
                    {
                        try
                        {
                            values["t:" + property.Id] = Value(property, terminal);
                        }
                        catch (Exception e)
                        {
                            values["t:" + property.Id] = "!" + e.GetType().Name;
                        }
                    }
                    values["customData"] = Hash(terminal.CustomData);
                }
                if (fat != null)
                {
                    foreach (
                        var pair in Storage(
                            fat.Storage,
                            previews,
                            grid.DisplayName + "." + blocks.Count + "."
                        )
                    )
                        values["s:" + pair.Key] = pair.Value;
                    values["logic"] = string.Join(",", Logic(fat));
                }
                values["block"] = slim.BlockDefinition.Id.ToString();
                values["integrity"] = slim.Integrity.ToString("R");
                blocks.Add(values);
            }
            var gridValues = Storage(grid.Storage, previews, grid.DisplayName + ".grid.")
                .ToDictionary(p => "s:" + p.Key, p => p.Value);
            gridValues["logic"] = string.Join(",", Logic(grid));
            gridValues["blocks"] = grid.BlocksCount.ToString();
            grids[grid.DisplayName] = new
            {
                id = grid.EntityId,
                grid = gridValues,
                blocks,
            };
        }
        return new { grids, previews };
    }

    public void Dispose() => harmony.UnpatchAll(harmony.Id);
}
