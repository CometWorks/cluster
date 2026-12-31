using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Sandbox.Game.Entities;
using VRage.Game.Entity;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-3363: where the game thread's time goes on a node below real time, one log line a minute at most. The unit loads
/// hold only what the grids' own updates cost, and a node with a huge base spent hundreds of ms/s beyond that.
///
/// The game thread is in one part at any moment. Entering a part ends the one around it until the part is left, so the
/// parts never overlap and add up to the wall time: two clock reads per part entered, some 40 a frame.
/// The top lists need a clock read or a lookup per entity, so they are sampled: every
/// <see cref="SampleEvery"/>th frame, and only while the last window was slow.
/// </summary>
internal static class MainThreadTime
{
    internal enum Part
    {
        /// <summary>Between two frames: the node is ahead and waits for the next one.</summary>
        Idle,

        /// <summary>In a frame, in none of the parts below. The other plugins' Update is here.</summary>
        Other,
        NetworkIn,
        Replication,
        Callbacks,
        Entities,

        /// <summary>The parallel entity updates: the game thread's share of them and its wait for the rest.</summary>
        EntitiesParallel,
        Scripts,
        Physics,

        /// <summary>The Havok step: the game thread's share of it and its wait for the Havok threads.</summary>
        PhysicsStep,

        /// <summary>Session components, those of mods included, without the parts they call.</summary>
        Components,
        Cluster,
        Count,
    }

    private static readonly string[] Names =
    {
        "idle",
        "other",
        "network_in",
        "replication",
        "callbacks",
        "entities",
        "entities_parallel",
        "scripts",
        "physics",
        "physics_step",
        "components",
        "cluster",
    };

    /// <summary>Has no common factor with 10 and 100, so the updates of every 10th and 100th frame are all sampled.</summary>
    private const int SampleEvery = 7;
    private const int Top = 5;
    private const double WindowSeconds = 10;

    /// <summary>Exclusive time per part. The clock is passed in, so the self-test needs no waiting.</summary>
    internal sealed class Parts
    {
        internal readonly long[] Ticks = new long[(int)Part.Count];
        private Part m_current;
        private long m_since;

        internal Parts(long now) => m_since = now;

        internal Part Enter(Part part, long now)
        {
            Part previous = m_current;
            Ticks[(int)previous] += now - m_since;
            m_since = now;
            m_current = part;
            return previous;
        }
    }

    private static readonly Dictionary<Type, long> s_types = new();
    private static readonly Dictionary<long, long> s_grids = new();
    private static readonly Dictionary<Type, long> s_components = new();

    private static Parts s_parts;
    private static int s_thread;
    private static bool s_sampling;
    private static bool s_sampledWindow;
    private static bool s_slow;
    private static int s_frames;
    private static int s_sampledFrames;
    private static long s_started;
    private static long s_nextLine;
    private static double s_gcMs;
    private static int s_gcs;
    private static (long Run, long Queued) s_scheduled;

    /// <summary>This frame is a sampled one and the caller is the game thread.</summary>
    internal static bool Sampling => s_sampling && Environment.CurrentManagedThreadId == s_thread;

    /// <summary>Starts a part; hand the result to <see cref="Leave"/>. Does nothing on other threads.</summary>
    internal static Part Enter(Part part) =>
        s_parts != null && Environment.CurrentManagedThreadId == s_thread
            ? s_parts.Enter(part, Stopwatch.GetTimestamp())
            : Part.Count;

    internal static void Leave(Part previous)
    {
        if (previous != Part.Count)
            s_parts?.Enter(previous, Stopwatch.GetTimestamp());
    }

    internal static void FrameStarts()
    {
        if (s_parts == null)
        {
            if (Below() == 0)
                return;
            s_thread = Environment.CurrentManagedThreadId;
            StartWindow(Stopwatch.GetTimestamp());
        }
        s_frames++;
        s_sampling = s_slow && s_frames % SampleEvery == 0;
        if (s_sampling)
            s_sampledFrames++;
        Enter(Part.Other);
    }

    internal static void FrameEnds()
    {
        if (s_parts == null)
            return;
        Enter(Part.Idle);
        s_sampling = false;
        long now = Stopwatch.GetTimestamp();
        double seconds = (now - s_started) / (double)Stopwatch.Frequency;
        if (seconds < 1)
            return;
        int every = Math.Max(5, ClusterConfig.GetInt("mainThread.logSeconds"));
        if (seconds < Math.Min(WindowSeconds, every))
            return;
        double below = Below();
        if (below == 0)
        {
            s_parts = null; // Off: nothing is timed until the setting is above 0 again.
            s_slow = false;
            return;
        }
        double speed = s_frames / seconds / 60;
        // A dormant spare runs its loop at a few Hz on purpose.
        s_slow =
            speed < below
            && !ClusterRuntime.IsDormant
            && Sandbox.Game.World.MySession.Static?.Ready == true;
        if (s_slow && s_sampledWindow && Environment.TickCount64 >= s_nextLine)
        {
            s_nextLine = Environment.TickCount64 + every * 1000L;
            MyLog.Default?.WriteLineAndConsole(Line(speed, seconds));
        }
        StartWindow(now);
    }

    private static double Below() =>
        double.Parse(
            ClusterConfig.Get("mainThread.logBelowSimSpeed"),
            CultureInfo.InvariantCulture
        );

    /// <summary>Charges a sampled entity update to its type and its grid.</summary>
    internal static void Sample(MyEntity entity, MyEntity top, long ticks)
    {
        Add(s_types, entity.GetType(), ticks);
        if (top is MyCubeGrid)
            Add(s_grids, top.EntityId, ticks);
    }

    /// <summary>Runs one session component's update and charges it what it spent outside the named parts.</summary>
    internal static void SampleComponent(object component, Action update)
    {
        Leave(Part.Components); // brings the counter up to date
        long before = s_parts.Ticks[(int)Part.Components];
        update();
        Leave(Part.Components);
        Add(s_components, component.GetType(), s_parts.Ticks[(int)Part.Components] - before);
    }

    private static void Add<T>(Dictionary<T, long> table, T key, long ticks) =>
        table[key] = table.TryGetValue(key, out long sum) ? sum + ticks : ticks;

    private static void StartWindow(long now)
    {
        s_parts = new Parts(now);
        s_started = now;
        s_sampledWindow = s_slow;
        s_frames = s_sampledFrames = 0;
        s_types.Clear();
        s_grids.Clear();
        s_components.Clear();
        s_gcMs = GC.GetTotalPauseDuration().TotalMilliseconds;
        s_gcs = GC.CollectionCount(0);
        s_scheduled = Scheduled();
    }

    private static string Line(double speed, double seconds)
    {
        double perSecond = 1000.0 / Stopwatch.Frequency / seconds;
        double sampledPerSecond = perSecond * s_frames / Math.Max(1, s_sampledFrames);
        var text = new StringBuilder("[ClusterPlugin] slow_main_thread sim=");
        text.Append(speed.ToString("F2", CultureInfo.InvariantCulture));
        text.Append(" seconds=").Append(Whole(seconds)).Append(" ms_per_s:");
        for (int i = 0; i < (int)Part.Count; i++)
            text.Append(' ')
                .Append(Names[i])
                .Append('=')
                .Append(Whole(s_parts.Ticks[i] * perSecond));
        // These overlap the parts: a GC pause or a wait for a core can hit any of them.
        text.Append(" of_it: gc=")
            .Append(Whole((GC.GetTotalPauseDuration().TotalMilliseconds - s_gcMs) / seconds))
            .Append('/')
            .Append(GC.CollectionCount(0) - s_gcs);
        (long run, long queued) = Scheduled();
        if (run != 0)
            text.Append(" cpu=")
                .Append(Whole((run - s_scheduled.Run) / 1e6 / seconds))
                .Append(" queued=")
                .Append(Whole((queued - s_scheduled.Queued) / 1e6 / seconds));
        text.Append(" grids=").Append(TopOf(s_grids, sampledPerSecond, id => id.ToString()));
        text.Append(" types=").Append(TopOf(s_types, sampledPerSecond, type => type.Name));
        text.Append(" session=").Append(TopOf(s_components, sampledPerSecond, type => type.Name));
        return text.ToString();
    }

    /// <summary>The largest entries as name:ms, largest first; "-" when there is none.</summary>
    internal static string TopOf<T>(Dictionary<T, long> table, double scale, Func<T, string> name)
    {
        string text = string.Join(
            ",",
            table
                .OrderByDescending(pair => pair.Value)
                .Take(Top)
                .Select(pair => name(pair.Key) + ":" + Whole(pair.Value * scale))
        );
        return text.Length == 0 ? "-" : text;
    }

    private static string Whole(double value) => value.ToString("F0", CultureInfo.InvariantCulture);

    /// <summary>Nanoseconds the calling thread ran and waited for a core since its start; zeros where unknown.</summary>
    private static (long Run, long Queued) Scheduled()
    {
        if (!OperatingSystem.IsLinux())
            return default;
        try
        {
            string[] fields = File.ReadAllText("/proc/thread-self/schedstat").Split(' ');
            return (
                long.Parse(fields[0], CultureInfo.InvariantCulture),
                long.Parse(fields[1], CultureInfo.InvariantCulture)
            );
        }
        catch (Exception)
        {
            return default; // a kernel without schedstats
        }
    }
}
