namespace ClusterRegistry;

internal static partial class SelfTest
{

    /// <summary>
    /// T-0373 (1), live 2026-10-02 07:04:35: the balance migration of 307625 off node-187 read the partition's
    /// registry row, and node-187 split the partition (topology-input, 07:04:35.264) before the handover reached
    /// Begin. The registry releases a row IN PLACE (Node = null) and hands out the live object, so Begin was called
    /// with a null source node and its node lookup threw ArgumentNullException ("Value cannot be null. (Parameter
    /// 'key')"). Here the split lands while the handover reads the source's partition report: the handover must be
    /// refused as a registry conflict (a stale generation), which the pass counts as that partition's failure.
    /// </summary>
    private static void TestHandoverOwnerRowReleasedInFlight()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException(
                    "handover-owner-row-released-in-flight: " + what
                );
        }
        ScriptedHandover? scripted = null;
        bool split = false;
        using (
            scripted = new ScriptedHandover(
                (call, nth) =>
                {
                    if (call != "source partitions" || nth != 1)
                        return 200;
                    GatewayRegistry registry = scripted!.Registry;
                    NodeRegistration source = registry.Nodes().Single(x => x.Node == "source");
                    ulong[] outputs = registry.AllocatePartitionIds(source.Node, source.Epoch, 2);
                    registry.ApplyLineage(
                        "t0373-split",
                        LineageKind.Split,
                        source.Node,
                        source.Epoch,
                        [
                            new(
                                ScriptedHandover.Partition,
                                registry.GetPartitionOwner(ScriptedHandover.Partition).Generation
                            ),
                        ],
                        outputs,
                        new() { [outputs[0]] = [1], [outputs[1]] = [2] },
                        1
                    );
                    split = true;
                    return 200;
                }
            )
        )
        {
            Exception? failure = scripted.Handover();
            Console.WriteLine(
                $"handover-owner-row-released-in-flight: split={split} failure={(failure == null ? "none" : DirectGateway.DescribeFailure(failure))}"
                    + $" owner={scripted.Owner} calls=[{string.Join(", ", scripted.Calls)}]"
            );
            Check(
                split,
                "the split did not land inside the handover (no pre-freeze partition report was read)"
            );
            Check(
                failure is not ArgumentNullException,
                "the released row reached the registry as a null node: " + failure?.Message
            );
            Check(
                failure is RegistryConflictException,
                "the handover of a partition that was split away was not refused as a conflict: "
                    + failure?.Message
            );
            Check(
                scripted.Count("source capture") == 0 && scripted.Registry.Incomplete().Length == 0,
                "the handover froze the source or left a record"
            );
        }

        // The log lines of the fix: once a minute per distinct key, and the type with the first frame of ours.
        Dictionary<string, DateTime> logged = [];
        DateTime now = DateTime.UtcNow;
        Check(
            DirectGateway.PassLogDue(logged, "partition 1|a", now)
                && !DirectGateway.PassLogDue(logged, "partition 1|a", now.AddSeconds(59)),
            "the same skip was logged twice within a minute"
        );
        Check(
            DirectGateway.PassLogDue(logged, "partition 2|a", now)
                && DirectGateway.PassLogDue(logged, "partition 1|b", now),
            "a different item or message was not logged"
        );
        Check(
            DirectGateway.PassLogDue(logged, "partition 1|a", now.AddSeconds(61)),
            "a skip that persists was not logged again after a minute"
        );
        for (int i = 0; i < 1000; i++)
            DirectGateway.PassLogDue(logged, "flood " + i, now.AddSeconds(200 + i));
        Check(logged.Count <= 257, "the log-due map grew without bound (" + logged.Count + ")");
        try
        {
            new Dictionary<string, int>().TryGetValue(NullKey()!, out _);
            Check(false, "no exception");
        }
        catch (ArgumentNullException e)
        {
            string described = DirectGateway.DescribeFailure(e);
            Check(
                described.StartsWith("System.ArgumentNullException: ", StringComparison.Ordinal)
                    && described.Contains("first frame: at ClusterRegistry."),
                "the failure detail names no type or no frame of ours: " + described
            );
        }
        static string? NullKey() => null;
    }
}
