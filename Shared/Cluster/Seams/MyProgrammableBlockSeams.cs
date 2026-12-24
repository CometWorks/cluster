using System;
using Sandbox.Game.Entities.Blocks;
using Sandbox.ModAPI;

namespace ClusterPlugin;

/// <summary>
/// Seams of Sandbox.Game.Entities.Blocks.MyProgrammableBlock.
/// Invoked from CreateInstance by Shared.Patches.MyProgrammableBlockPatch.
/// </summary>
public static class MyProgrammableBlockSeams
{
    // ClusterPlugin seam adapter for ProgrammableBlockMigrationPatch.PrepareProgram: called right
    // after the vanilla lazy IGC_ContextGetter assignment and before the script constructor runs.
    public static Action<MyProgrammableBlock, IMyGridProgram> ClusterPrepareProgram;

    // SE-3050, ScriptMemory.Restore: called where the script's constructor would run. True: the instance
    // got its memory from the node the unit came from, and the constructor is skipped.
    public static Func<MyProgrammableBlock, IMyGridProgram, bool> ClusterRestoreProgram;

    // SE-3050, ScriptMemory.Recompiled: a player or the game asked for a new instance.
    public static Action<MyProgrammableBlock> ClusterRecompiled;

    // SE-3050, ScriptMemory.Closed.
    public static Action<MyProgrammableBlock> ClusterClosed;
}
