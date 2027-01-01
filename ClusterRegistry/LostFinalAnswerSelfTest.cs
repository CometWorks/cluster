using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3181: the World Authority registers its Final and reports Empty, and that answer gets lost. Its save loop
    /// (WorldAuthorityPersistence.WriteLoop) retries both steps, but the Registry takes no save from an Empty node.
    /// Without <see cref="RegisterOnce"/> it was refused for good and the process never exited.
    /// </summary>
    private static void TestLostFinalAnswer()
    {
        string directory = Directory.CreateTempSubdirectory("gw-lost-final-").FullName;
        try
        {
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => DateTimeOffset.UnixEpoch
            );
            NodeRegistration authority = registry.RegisterNode(
                Join("wa", "wa", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            registry.BeginShutdown(false, TimeSpan.FromMinutes(1));
            void Register() =>
                registry.RegisterGlobalSave(
                    new(authority.AuthorityGeneration, 1),
                    authority.Node,
                    authority.Epoch,
                    SaveKind.Final,
                    1,
                    "final",
                    1,
                    "wa/final"
                );
            var registration = new RegisterOnce();
            int attempts = 0;
            void Attempt()
            {
                attempts++;
                registration.Run(() =>
                {
                    if (attempts == 1)
                        throw new TaskCanceledException("the Final got lost");
                    Register();
                });
                registry.MarkEmpty(authority.Node, authority.Epoch);
                if (attempts == 2)
                    throw new TaskCanceledException("the answer to Empty got lost");
            }
            for (bool done = false; !done; )
                try
                {
                    Attempt();
                    done = true;
                }
                catch (TaskCanceledException) { }
            Assert(attempts == 3);
            Assert(registry.NewestGlobalSave()?.Kind == SaveKind.Final && registry.ShutdownReady());
            AssertConflict(Register); // what the retry ran into
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
