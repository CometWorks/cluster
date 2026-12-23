using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.Game.World;
using Shared.Patches;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// T-0292: which units move FAST - faster than placement can follow. Until it slows down again, a player in a
/// fast unit wakes no other unit and placement leaves the player out (SE-2899).
/// </summary>
/// <remarks>
/// SPEED IS MEASURED FROM POSITIONS OVER TIME, never read from Physics.LinearVelocity or from a
/// speed mod's configured limit (Viktor 2026-09-29): a warp drive (STC 4.0) moves the grid by
/// teleporting it ahead every tick with no physics velocity at all, and speed mods change their
/// limits by dynamic rules mid-flight. Each member's world position is sampled at most once per
/// <see cref="MinSampleSeconds"/>; speed = displacement / elapsed time between two samples.
///
/// THE THRESHOLD FOLLOWS THE SYNC DISTANCE (Viktor 2026-09-29): fast = faster than SyncDistance / 3 m/s,
/// i.e. the member crosses its own sync distance in under 3 s. The sync distance is the one in use,
/// the outermost replication layer (MyLayers, set from the world's SyncDistance at load); the default
/// 3000 m gives 1000 m/s. <c>fast.enterMps</c> "auto" (the default) derives it; a number overrides it
/// (the bench red switches the state off with a huge value). <see cref="Threshold"/> names the source,
/// and the tracker logs it once per value (fast_threshold).
///
/// HYSTERESIS AND DWELL, relative to the threshold T. A member ENTERS fast after <c>fast.enterSamples</c>
/// consecutive samples above T, and LEAVES after <c>fast.exitSamples</c> consecutive samples below
/// <c>fast.exitFraction</c> x T. Defaults 2 samples in, 5 samples below 0.8 T out (1000 / 800 m/s at the
/// default sync distance): a single teleport (respawn, admin move, one warp hop) is one spike and never
/// enters, and a ship cruising at the threshold does not flap.
///
/// MEASUREMENT TOLERANCE. "Faster than T" means faster by more than <c>fast.enterMarginFraction</c> x T
/// (default 0.01, 10 m/s at T = 1000): a speed mod that caps ships at exactly 1000 m/s (Max Speed 1000,
/// the mod chosen for the cluster) holds them AT the threshold, and a position-over-time reading of such a
/// ship scatters around 1000 by the integration and sampling error. Without the margin two readings of
/// 1000.x in a row would put an ordinary max-speed cruiser in the fast state.
///
/// TIME. The node passes GAME time (gameplay frames x 1/60 s), not wall time: positions advance per
/// simulation step, so displacement over game time is the ship's own speed, independent of frame
/// jitter and of the sim-speed ratio. The World Authority's player positions arrive on its own clock,
/// so it passes wall time and <c>holdUnchangedSeconds</c>.
///
/// A member here is a unit the node simulates, sampled at its bounding sphere's center (GhostGrids.Placement);
/// its grids move together.
/// </remarks>
internal sealed class FastMotionTracker
{
    internal const double MinSampleSeconds = 0.9;

    private sealed class State
    {
        public bool Sampled;
        public Vector3D Position;
        public double Time;
        public double Speed;
        public int Above;
        public int Below;
        public bool Fast;
        public double Since;
    }

    private readonly Dictionary<long, State> m_states = new Dictionary<long, State>();

    // The self-test pins the threshold; everything else derives it (null).
    private readonly double? m_enterMps;
    private static double s_logged;

    public FastMotionTracker(double? enterMps = null) => m_enterMps = enterMps;

    /// <summary>Fired on the game thread for every member that entered (true) or left (false) the fast state, with its
    /// speed.</summary>
    public event Action<long, bool, double> Transition;

    public static double EnterMps => Threshold().Mps;
    public static double EnterMarginMps => EnterMps * Fraction("fast.enterMarginFraction");

    /// <summary>The fast threshold in m/s and where it came from (see the remarks).</summary>
    public static (double Mps, string Source) Threshold()
    {
        string configured = ClusterConfig.Get("fast.enterMps");
        if (!string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase))
            return (
                double.Parse(configured, CultureInfo.InvariantCulture),
                "fast.enterMps=" + configured
            );
        double sync = MyLayersHelper.SyncDistance();
        string source = "sync distance in use (MyLayers)";
        if (sync <= 0 && MySession.Static?.Settings != null)
        {
            sync = MySession.Static.Settings.SyncDistance;
            source = "world SyncDistance (session settings)";
        }
        if (sync <= 0)
        {
            sync = 3000;
            source = "vanilla default SyncDistance (no session yet)";
        }
        return (
            sync / 3.0,
            string.Format(CultureInfo.InvariantCulture, "{0} {1:F0} m / 3", source, sync)
        );
    }

    private static double Fraction(string key) =>
        double.Parse(ClusterConfig.Get(key), CultureInfo.InvariantCulture);

    public static int EnterSamples => Math.Max(1, ClusterConfig.GetInt("fast.enterSamples"));
    public static int ExitSamples => Math.Max(1, ClusterConfig.GetInt("fast.exitSamples"));

    /// <summary>Start ID in the fast state at POSITION/NOW (T-0292: it arrived fast from another node). It leaves
    /// by the normal exit dwell, measured from here; no Transition fires for the seed itself.</summary>
    public void Seed(long id, Vector3D position, double now, double speed) =>
        m_states[id] = new State
        {
            Sampled = true,
            Position = position,
            Time = now,
            Speed = speed,
            Fast = true,
            Since = now,
        };

    public bool IsFast(long id) => m_states.TryGetValue(id, out State state) && state.Fast;

    /// <summary>The latest sample's speed.</summary>
    public double SpeedOf(long id) => m_states.TryGetValue(id, out State state) ? state.Speed : 0;

    private static double LoggedThreshold()
    {
        (double mps, string source) = Threshold();
        if (mps != s_logged)
        {
            s_logged = mps;
            VRage.Utils.MyLog.Default?.WriteLineAndConsole(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "[ClusterPlugin] fast_threshold enterMps={0:F0} (+{1:F0} margin, x{2}) exitMps={3:F0} (x{4}) source={5}",
                    mps,
                    mps * Fraction("fast.enterMarginFraction"),
                    EnterSamples,
                    mps * Fraction("fast.exitFraction"),
                    ExitSamples,
                    source
                )
            );
        }
        return mps;
    }

    /// <summary>
    /// Feed the current member positions. Members not seen again are forgotten (a member that
    /// leaves this node - handover, close - starts from scratch wherever it lands).
    /// </summary>
    /// <param name="holdUnchangedSeconds">For positions that refresh slower than they are sampled (the
    /// World Authority's position registry): a position identical to the last sample is "no new data"
    /// rather than "stopped" until this many seconds have passed, so a refresh cadence of 2 s does not
    /// alternate 0 and 2x the speed and defeat the dwell. 0 (the node's own entities) takes every sample.</param>
    public void Sample(
        IEnumerable<KeyValuePair<long, Vector3D>> positions,
        double now,
        double holdUnchangedSeconds = 0
    )
    {
        double threshold = m_enterMps ?? LoggedThreshold();
        double enter = threshold * (1 + Fraction("fast.enterMarginFraction")),
            exit = threshold * Fraction("fast.exitFraction");
        int enterSamples = EnterSamples,
            exitSamples = ExitSamples;
        HashSet<long> seen = new HashSet<long>();
        foreach ((long id, Vector3D position) in positions)
        {
            seen.Add(id);
            if (!m_states.TryGetValue(id, out State state))
                m_states[id] = state = new State();
            if (!state.Sampled)
            {
                state.Sampled = true;
                state.Position = position;
                state.Time = now;
                continue;
            }
            double elapsed = now - state.Time;
            if (elapsed < MinSampleSeconds)
                continue;
            if (
                holdUnchangedSeconds > 0
                && position == state.Position
                && elapsed < holdUnchangedSeconds
            )
                continue;
            state.Speed = Vector3D.Distance(position, state.Position) / elapsed;
            state.Position = position;
            state.Time = now;
            if (!state.Fast)
            {
                state.Above = state.Speed > enter ? state.Above + 1 : 0;
                if (state.Above >= enterSamples)
                {
                    state.Fast = true;
                    state.Since = now;
                    state.Below = 0;
                    Transition?.Invoke(id, true, state.Speed);
                }
            }
            else
            {
                state.Below = state.Speed < exit ? state.Below + 1 : 0;
                if (state.Below >= exitSamples)
                {
                    state.Fast = false;
                    state.Since = now;
                    state.Above = 0;
                    Transition?.Invoke(id, false, state.Speed);
                }
            }
        }
        if (seen.Count != m_states.Count)
            foreach (long gone in m_states.Keys.Where(id => !seen.Contains(id)).ToArray())
                m_states.Remove(gone);
    }
}
