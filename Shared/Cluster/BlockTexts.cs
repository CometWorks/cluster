using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Replication;
using Sandbox.ModAPI.Ingame;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3107: what a player replaces as a whole by editing it: texts and block groups. A player who edits an old one overwrites the newer
/// one, so a client has to have the current ones. A text is no synced property: the game sends it once, when it changes.
/// SE-3369: the same goes for the settings here, like a sorter's filter.
/// </summary>
internal static class BlockTexts
{
    /// <summary>The most characters that go out in one update, to all clients: the rest waits for the next one. Custom
    /// data may have 64,000, a program 100,000: the first block goes whatever its size.</summary>
    private const int MaxLength = 100_000;

    /// <summary>What a block costs besides its texts.</summary>
    private const int PerBlock = 200;

    /// <summary>In place of a hash: nobody knows what the client has.</summary>
    internal const uint Unknown = 0;

    /// <summary>Stands for the grid itself, whose name is a text as well.</summary>
    internal static readonly Vector3I GridCell = new(short.MinValue);

    private static long m_sent;

    /// <summary>Every update.</summary>
    internal static void Tick() => m_sent = 0;

    internal static bool Fits(MyEntity owner) =>
        m_sent == 0 || m_sent < MaxLength && m_sent + LengthOf(owner) <= MaxLength;

    /// <summary>Each text with what sends it to the clients.</summary>
    private static IEnumerable<(string Text, Action Send)> Of(MyEntity owner)
    {
        if (owner is MyCubeGrid grid)
        {
            string title = grid.DisplayName ?? "";
            yield return (
                title,
                () => MyMultiplayer.RaiseEvent(grid, x => x.OnChangeDisplayNameRequest, title)
            );
            // Not a text, but a player who saves a group replaces its whole list. One that is gone stays on the client.
            foreach (
                MyBlockGroup group in grid
                    .BlockGroups.Where(group => group.Blocks.Count > 0)
                    .OrderBy(group => group.Name.ToString(), StringComparer.Ordinal)
            )
                yield return (
                    group.Name
                        + ":"
                        + string.Join(',', group.Blocks.Select(block => block.EntityId).Order()),
                    () => grid.ModifyGroup(group)
                );
            yield break;
        }
        var block = (MyTerminalBlock)owner;
        string name = block.CustomName?.ToString() ?? "",
            data = block.CustomData;
        yield return (name, () => MyMultiplayer.RaiseEvent(block, x => x.SetCustomNameEvent, name));
        yield return (
            data,
            () => MyMultiplayer.RaiseEvent(block, x => x.OnCustomDataChanged, data)
        );
        if (block.Components.TryGet(out MyMultiTextPanelComponent panels))
            for (int i = 0; i < panels.SurfaceCount; i++)
            {
                int screen = i;
                string text = panels.GetPanelComponent(i)?.Text ?? "";
                yield return (
                    text,
                    () => MyMultiplayer.RaiseEvent(panels, x => x.OnChangeTextRequest, screen, text)
                );
                if (panels.GetPanelComponent(i) is { } images)
                    yield return Images(
                        images,
                        old =>
                            MyMultiplayer.RaiseEvent(
                                panels,
                                x => x.OnRemoveSelectedImageSuccess,
                                screen,
                                old
                            ),
                        now =>
                            MyMultiplayer.RaiseEvent(
                                panels,
                                x => x.OnSelectImageSuccess,
                                screen,
                                now
                            )
                    );
            }
        switch (block)
        {
            case MyTextPanel panel:
            {
                string text = panel.PublicDescription.ToString(),
                    title = panel.PublicTitle.ToString();
                yield return (
                    text,
                    () => MyMultiplayer.RaiseEvent(panel, x => x.OnChangeDescription, text, true)
                );
                yield return (
                    title,
                    () => MyMultiplayer.RaiseEvent(panel, x => x.OnChangeTitle, title, true)
                );
                if (panel.PanelComponent is { } images)
                    yield return Images(
                        images,
                        old =>
                            MyMultiplayer.RaiseEvent(
                                panel,
                                x => x.OnRemoveSelectedImageRequest,
                                old
                            ),
                        now => MyMultiplayer.RaiseEvent(panel, x => x.OnSelectImageRequest, now)
                    );
                break;
            }
            // Without a program the client's editor shows the template.
            case MyProgrammableBlock { m_programData: { } program } programmable:
                yield return (
                    program,
                    () =>
                        MyMultiplayer.RaiseEvent(
                            programmable,
                            x => x.UpdateProgram,
                            StringCompressor.CompressString(program)
                        )
                );
                break;
            case MyBeacon beacon:
            {
                string text = beacon.HudText.ToString();
                yield return (
                    text,
                    () => MyMultiplayer.RaiseEvent(beacon, x => x.SetHudTextEvent, text)
                );
                break;
            }
            case MyRadioAntenna antenna:
            {
                string text = antenna.HudText.ToString();
                yield return (
                    text,
                    () => MyMultiplayer.RaiseEvent(antenna, x => x.SetHudTextEvent, text)
                );
                break;
            }
            // A name that is gone stays on the client: the game takes it off only with the button's action.
            case MyButtonPanel buttons:
                foreach ((int button, string text) in buttons.m_customButtonNames.Dictionary)
                    yield return (
                        text ?? "",
                        () =>
                            MyMultiplayer.RaiseEvent(
                                buttons,
                                x => x.SetButtonName,
                                text ?? "",
                                button
                            )
                    );
                break;
            case MyMedicalRoom room:
            {
                string text = room.SpawnName.ToString();
                yield return (
                    text,
                    () => MyMultiplayer.RaiseEvent(room, x => x.SetSpawnTextEvent, text)
                );
                break;
            }
            case MySurvivalKit kit:
            {
                string text = kit.SpawnName.ToString();
                yield return (
                    text,
                    () => MyMultiplayer.RaiseEvent(kit, x => x.SetSpawnTextEvent, text)
                );
                break;
            }
            case MyGasTank tank:
            {
                bool stockpile = tank.m_isStockpiling;
                yield return (
                    stockpile ? "stockpile" : "",
                    () => MyMultiplayer.RaiseEvent(tank, x => x.OnStockpileModeCallback, stockpile)
                );
                break;
            }
            case MyAssembler assembler:
            {
                bool taking = assembler.m_disassembleEnabled,
                    repeat = assembler.m_repeatAssembleEnabled,
                    repeatTaking = assembler.m_repeatDisassembleEnabled;
                yield return (
                    $"{taking} {repeat} {repeatTaking}",
                    () =>
                    {
                        MyMultiplayer.RaiseEvent(assembler, x => x.ModeSwitchClient, taking);
                        MyMultiplayer.RaiseEvent(
                            assembler,
                            x => x.RepeatEnabledCallback,
                            false,
                            repeat
                        );
                        MyMultiplayer.RaiseEvent(
                            assembler,
                            x => x.RepeatEnabledCallback,
                            true,
                            repeatTaking
                        );
                        // The client swaps its two queues with the mode.
                        DeltaAppliers.TellUnsynced(GridBlocks.OnlyClient, assembler);
                    }
                );
                break;
            }
            case MyConveyorSorter sorter:
            {
                MyConveyorSorterMode mode = sorter.IsWhitelist
                    ? MyConveyorSorterMode.Whitelist
                    : MyConveyorSorterMode.Blacklist;
                List<MyInventoryItemFilter> filter = new();
                ((Sandbox.ModAPI.Ingame.IMyConveyorSorter)sorter).GetFilterList(filter);
                yield return (
                    mode
                        + string.Join(
                            ',',
                            filter
                                .Select(item => $"{item.ItemId} {item.AllSubTypes}")
                                .Order(StringComparer.Ordinal)
                        ),
                    () =>
                        MyMultiplayer.RaiseEvent(
                            sorter,
                            x => x.DoSetupFilter,
                            mode,
                            filter
                                .Select(item => new MyTuple<SerializableDefinitionId, bool>(
                                    item.ItemId,
                                    item.AllSubTypes
                                ))
                                .ToList()
                        )
                );
                break;
            }
            // The blueprint is not sent.
            case MyProjectorBase projector:
            {
                Vector3I offset = projector.m_projectionOffset,
                    turned = projector.m_projectionRotation;
                float scale = projector.m_projectionScale;
                bool buildable = projector.m_showOnlyBuildable;
                yield return (
                    FormattableString.Invariant($"{offset} {turned} {scale:R} {buildable}"),
                    () =>
                        MyMultiplayer.RaiseEvent(
                            projector,
                            x => x.OnOffsetChangedSuccess,
                            offset,
                            turned,
                            scale,
                            buildable
                        )
                );
                break;
            }
            case MyWarhead warhead:
            {
                bool counting = warhead.IsCountingDown;
                yield return (
                    counting ? "counting" : "",
                    () => MyMultiplayer.RaiseEvent(warhead, x => x.SetCountdownClient, counting)
                );
                break;
            }
            case MyEventControllerBlock controller:
                yield return Chosen(
                    controller,
                    controller.m_selectedBlocks.Keys.Union(
                        controller.m_selectedBlockIds ?? Enumerable.Empty<long>()
                    ),
                    old => MyMultiplayer.RaiseEvent(controller, x => x.RemoveBlocks, old),
                    now => MyMultiplayer.RaiseEvent(controller, x => x.AddBlocks, now)
                );
                break;
            case MyTurretControlBlock turret:
                yield return Chosen(
                    turret,
                    turret.m_boundTools.Keys,
                    old => MyMultiplayer.RaiseEvent(turret, x => x.ToolUnselectionRequest, old),
                    now => MyMultiplayer.RaiseEvent(turret, x => x.ToolSelectionRequest, now)
                );
                break;
        }
    }

    /// <summary>The images a screen shows. The events only add and remove, and nobody knows what the client has: all go,
    /// then the right ones come.</summary>
    private static (string, Action) Images(
        MyTextPanelComponent screen,
        Action<int[]> remove,
        Action<int[]> add
    )
    {
        List<MyLCDTextureDefinition> shown = screen.SelectedTexturesToDraw;
        return (
            string.Join(',', shown.Select(image => image.Id.SubtypeName)),
            () =>
            {
                remove(Enumerable.Range(0, screen.Definitions.Count).ToArray());
                add(shown.Select(image => screen.Definitions.IndexOf(image)).ToArray());
            }
        );
    }

    /// <summary>The blocks a player picked for a controller, sent the same way.</summary>
    private static (string, Action) Chosen(
        MyTerminalBlock controller,
        IEnumerable<long> picked,
        Action<List<long>> remove,
        Action<List<long>> add
    )
    {
        List<long> ids = picked.Order().ToList();
        return (
            string.Join(',', ids),
            () =>
            {
                List<long> others = MyCubeGridGroups
                    .Static.Logical.GetGroupNodes(controller.CubeGrid)
                    .SelectMany(grid => grid.GetFatBlocks())
                    .OfType<MyTerminalBlock>()
                    .Select(block => block.EntityId)
                    .Except(ids)
                    .ToList();
                // Up to 8 bytes each, for every block of the ship.
                m_sent += 8 * others.Count;
                remove(others);
                add(ids);
            }
        );
    }

    /// <summary>The grid or the terminal block that a cell of <see cref="HashesOf"/> stands for.</summary>
    internal static MyEntity At(MyCubeGrid grid, Vector3I cell) =>
        cell == GridCell ? grid
        : grid.GetCubeBlock(cell) is { FatBlock: MyTerminalBlock block } slim
        && slim.Position == cell
            ? block
        : null;

    internal static Dictionary<Vector3I, uint> HashesOf(MyCubeGrid grid)
    {
        Dictionary<Vector3I, uint> all = new() { [GridCell] = HashOf(grid) };
        foreach (MySlimBlock block in grid.CubeBlocks)
            if (block.FatBlock is MyTerminalBlock terminal)
                all[block.Position] = HashOf(terminal);
        return all;
    }

    internal static uint HashOf(MyEntity owner) => HashOf(Of(owner).Select(one => one.Text));

    internal static uint HashOf(IEnumerable<string> texts)
    {
        ulong hash = 0;
        foreach (string text in texts)
        {
            // Eight bytes at a time: a text can be long.
            hash = StableNetworkIds.Mix(hash ^ (ulong)text.Length);
            ReadOnlySpan<char> rest = text;
            foreach (ulong part in MemoryMarshal.Cast<char, ulong>(rest))
                hash = StableNetworkIds.Mix(hash ^ part);
            foreach (char left in rest[(rest.Length & ~3)..])
                hash = StableNetworkIds.Mix(hash ^ left);
        }
        return Math.Max((uint)StableNetworkIds.Mix(hash), Unknown + 1);
    }

    /// <summary>Over all blocks, whatever their order.</summary>
    internal static ulong SumOf(Dictionary<Vector3I, uint> hashes)
    {
        ulong sum = 0;
        foreach ((Vector3I at, uint hash) in hashes)
            sum += StableNetworkIds.Mix(
                StableNetworkIds.Mix(((ulong)(uint)at.X << 32) | (uint)at.Y)
                    + (((ulong)(uint)at.Z << 32) | hash)
            );
        return sum;
    }

    private static long LengthOf(MyEntity owner) => Of(owner).Sum(one => (long)one.Text.Length);

    /// <summary>Game thread: all texts of a grid or a block. One of a block reaches only a client that has the block's own
    /// replicable. <paramref name="client"/>: 0 for all that have it.</summary>
    internal static void Send(ulong client, MyEntity owner)
    {
        m_sent += PerBlock;
        GridBlocks.Only(
            client,
            () =>
            {
                foreach ((string text, Action send) in Of(owner))
                {
                    m_sent += text.Length;
                    send();
                }
            }
        );
    }

    /// <summary>The requests that carry such a text.</summary>
    private static readonly HashSet<string> Edits =
    [
        nameof(MyCubeGrid.OnChangeDisplayNameRequest),
        nameof(MyCubeGrid.OnModifyGroupSuccess),
        nameof(MyTerminalBlock.SetCustomNameEvent),
        nameof(MyTerminalBlock.OnCustomDataChanged),
        nameof(MyMultiTextPanelComponent.OnChangeTextRequest),
        nameof(MyTextPanel.OnChangeDescription),
        nameof(MyTextPanel.OnChangeTitle),
        nameof(MyProgrammableBlock.UpdateProgram),
        nameof(MyBeacon.SetHudTextEvent),
        nameof(MyButtonPanel.SetButtonName),
        nameof(MyMedicalRoom.SetSpawnTextEvent),
    ];

    /// <summary>Game thread: this node refused a client's edit. The client already shows it as if it were saved, so it gets
    /// the texts that count.</summary>
    internal static void Refused(string request, IMyReplicable target, ulong client)
    {
        if (request == null || !Edits.Contains(request))
            return;
        // A screen's event comes from a component of the block.
        for (IMyReplicable one = target; one != null; one = one.GetParent())
        {
            MyEntity owner = one switch
            {
                MyTerminalReplicable { Instance: MyTerminalBlock block } => block,
                MyCubeGridReplicable { Instance: { } grid } => grid,
                _ => null,
            };
            if (owner == null)
                continue;
            Send(client, owner);
            return;
        }
    }

    /// <summary>What a patch of the live grid from <paramref name="changed"/> may give other texts, with the hashes of
    /// now. Null when no client can have it.</summary>
    internal static Dictionary<MyEntity, uint> Before(
        MyEntity entity,
        MyObjectBuilder_EntityBase changed
    )
    {
        if (entity is not MyCubeGrid grid || MyExternalReplicable.FindByObject(grid) == null)
            return null;
        HashSet<long> ids = ((MyObjectBuilder_CubeGrid)changed)
            .CubeBlocks.Select(block => block.EntityId)
            .ToHashSet();
        Dictionary<MyEntity, uint> before = new() { [grid] = HashOf(grid) };
        foreach (MyCubeBlock block in grid.GetFatBlocks())
            if (block is MyTerminalBlock && ids.Contains(block.EntityId))
                before[block] = HashOf(block);
        return before;
    }

    /// <summary>The patch set the texts without a word to the clients.</summary>
    internal static void SendChanged(Dictionary<MyEntity, uint> before)
    {
        if (before == null)
            return;
        foreach ((MyEntity owner, uint hash) in before)
            if (HashOf(owner) != hash)
                Send(0, owner);
    }
}
