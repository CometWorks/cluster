using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2943: a Closed owner whose grant lost its target still goes Empty. The owner took the unit's final state while
    /// the grant was pending; the target died, ReconcileUnits gave the unit back at a new epoch, and the Registry refuses
    /// Empty until a save at that epoch is in. The node's final pass sends the state it took again at the new epoch
    /// (FinalUnitStep.Resend); before, it counted the old save as done, never reported Empty and was killed at the drain
    /// deadline (Models/UnitSaves, GrantLostStuck.cfg).
    /// </summary>
    private static void TestUnitGrantLostClosed()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-grant-lost-closed: " + what);
        }
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"];
        Check(SaveOf(bed.Registry, TestUnit, one, 100), "one saved its unit");
        bed.Registry.GrantUnit(TestUnit, "two");
        bed.Registry.CloseNode(one.Node, one.Epoch);
        long taken = bed.Row.Epoch;
        Check(SaveOf(bed.Registry, TestUnit, one, 200, durable: true), "one's final save");
        bed.Lose("two");
        UnitRow back = bed.Row;
        Check(
            back.Owner.Node == "one" && back.Grant == null && back.Epoch > taken,
            $"the grant with a lost target gives the unit back to one at a new epoch, not {back.Owner.Node}@{back.Epoch}"
        );
        string? Refused()
        {
            try
            {
                bed.Registry.MarkEmpty(one.Node, one.Epoch);
                return null;
            }
            catch (RegistryBusyException busy)
            {
                return busy.Message;
            }
        }
        Check(Refused() != null, "one can't go Empty on the save of the old epoch");
        Check(
            FinalUnitStep.Decide(taken, back.Epoch, 0) == FinalUnitStep.Action.Resend,
            "the final pass sends the state it took again at the new epoch"
        );
        Check(SaveOf(bed.Registry, TestUnit, one, 300, durable: true), "the save again");
        Check(Refused() == null, "then one goes Empty");
        Check(
            FinalUnitStep.Decide(back.Epoch, back.Epoch, 0) == FinalUnitStep.Action.Keep,
            "a state taken at the owned epoch stands"
        );
        Check(
            FinalUnitStep.Decide(null, back.Epoch, 2) == FinalUnitStep.Action.Retake,
            "a live unit without a final state is taken"
        );
        Check(
            FinalUnitStep.Decide(null, back.Epoch, 0) == FinalUnitStep.Action.Keep,
            "a unit whose resume runs is waited for"
        );
        Check(
            FinalUnitStep.Decide(taken, back.Epoch, 2) == FinalUnitStep.Action.Retake,
            "a unit live again at the new epoch is taken again"
        );
    }
}
