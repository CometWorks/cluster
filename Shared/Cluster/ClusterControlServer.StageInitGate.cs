using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Threading;
using Havok;

namespace ClusterPlugin;

internal sealed partial class ClusterControlServer
{
    /// <summary>
    /// SE-2835: lets the staged builds keep the parallel entity update on, through the Performance plugin's init
    /// gate.
    ///
    /// A staged build runs entity Init off the game thread, which must not overlap a parallel update (SE-31669), so
    /// the staging put the orchestrator in serial mode for its whole window: while a big partition was built, every
    /// entity update of the node ran on the game thread alone. Performance's BackgroundGridInit closes a gate around
    /// each parallel update, and a builder inside the gate parks at a safe point between two blocks until the update
    /// is done (Shared.Patches.Entities.InitGate in the Performance plugin). When that gate is active and
    /// <c>import.stageInitGate</c> is true, a plan's builds enter it instead of forcing serial mode.
    ///
    /// Gated builds run on the dedicated threads here, never on ParallelTasks workers: the game thread helps run
    /// queued tasks while it waits for a parallel update, and it would wait forever for itself on a build that enters
    /// the closed gate. A build parked on a worker would also take that worker from the update.
    /// </summary>
    internal static class StageInitGate
    {
        private const string GateType = "Shared.Patches.Entities.InitGate";

        private static bool resolved;
        private static Func<bool> active;
        private static Action enter;
        private static Action exit;

        /// <summary>Why a plan starting now cannot build through the gate; null when it can. Read once per plan.</summary>
        public static string WhyNot()
        {
            if (!ClusterConfig.GetBool("import.stageInitGate"))
                return "off";
            Resolve();
            if (active == null)
                return "no Performance gate";
            return active() ? null : "Performance BackgroundGridInit off";
        }

        private static void Resolve()
        {
            if (resolved)
                return;
            resolved = true;
            try
            {
                Type type = AppDomain
                    .CurrentDomain.GetAssemblies()
                    .Where(assembly => assembly.GetName().Name == "Performance")
                    .Select(assembly => assembly.GetType(GateType, false))
                    .FirstOrDefault(found => found != null);
                if (type == null)
                    return;
                MethodInfo getActive = type.GetProperty("Active")?.GetGetMethod();
                MethodInfo enterMethod = type.GetMethod("Enter", Type.EmptyTypes);
                MethodInfo exitMethod = type.GetMethod("Exit", Type.EmptyTypes);
                if (getActive == null || enterMethod == null || exitMethod == null)
                {
                    Log(
                        "stage_init_gate: the Performance plugin's InitGate has no Active, Enter or Exit"
                    );
                    return;
                }
                enter = (Action)Delegate.CreateDelegate(typeof(Action), enterMethod);
                exit = (Action)Delegate.CreateDelegate(typeof(Action), exitMethod);
                active = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getActive);
            }
            catch (Exception e)
            {
                Log("stage_init_gate: lookup failed: " + e.Message);
                active = null;
            }
        }

        /// <summary>Builder thread: runs one build inside the gate.</summary>
        public static void Build(Action build)
        {
            enter();
            try
            {
                build();
            }
            finally
            {
                exit();
            }
        }

        // The builder threads: started as needed, at most as many as builds run at once, kept for the next plan. Each
        // is a Havok thread, as the ParallelTasks workers are, since Init builds physics shapes.
        private static readonly BlockingCollection<Action> Queue = new BlockingCollection<Action>();
        private static int threads;
        private static int idle;

        /// <summary>Runs <paramref name="work"/> on a builder thread.</summary>
        public static void Start(Action work)
        {
            lock (Queue)
            {
                if (idle > 0)
                    idle--;
                else
                    new Thread(Run)
                    {
                        Name = "Cluster stage builder " + ++threads,
                        IsBackground = true,
                    }.Start();
            }
            Queue.Add(work);
        }

        private static void Run()
        {
            HkBaseSystem.InitThread(Thread.CurrentThread.Name);
            foreach (Action work in Queue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                }
                catch (Exception e)
                {
                    Log("stage_init_gate: builder thread: " + e);
                }
                lock (Queue)
                    idle++;
            }
        }
    }
}
