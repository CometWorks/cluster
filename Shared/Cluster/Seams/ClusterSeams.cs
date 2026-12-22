using System;
using System.Collections.Generic;
using System.Xml.Linq;

namespace ClusterPlugin;

/// <summary>
/// Seams of the cluster plugins themselves, for the test utility plugin (Test/ClusterTestPlugin).
/// </summary>
/// <remarks>
/// Same convention as the game seams next to this file (<see cref="MyCubeBlockSeams"/>): a static
/// field the product reads and nothing in the product writes. Every member here is INERT while it is
/// null - a release deployment carries no test plugin, so the behaviour behind these seams cannot be
/// reached at all (CleanupPlan.md "Done when": the cluster plugins contain no test-only endpoints or
/// test hooks). Keep it that way: a seam is a null check on a path that already exists, never a
/// branch that does test-only work.
/// </remarks>
public static class ClusterSeams
{
    /// <summary>
    /// Partitioning.md §6.10 / P3-HND-03: perturbs the NORMALISED target document of the import
    /// round-trip gate, so the comparison fails deterministically and the abort path can be observed.
    /// Receives the residual list as well, to report a perturbation that could not be applied.
    /// </summary>
    /// <remarks>
    /// Set = the gate's two shortcuts (raw byte equality, and the chunked compare against a prepared
    /// source) are bypassed in ClusterControlServer.CompareImportedState, because neither of them
    /// walks the document this runs on and both would answer "identical" over a perturbed import.
    /// </remarks>
    public static volatile Action<XDocument, List<string>> CorruptImportedDocument;

    /// <summary>
    /// SE-2199 test seam: while true, adopt-ready answers "not ready", so a test can freeze a target after its import
    /// answered and before it adopts the client (P2-FREEZE-REHANDOVER). Null or false in production.
    /// </summary>
    public static volatile Func<bool> HoldAdoptReady;

    /// <summary>
    /// SE-2940 test seam: while true, character-arrive fails, so a test can fail a follow after the release.
    /// Null or false in production.
    /// </summary>
    public static volatile Func<bool> HoldArrive;

    /// <summary>
    /// SE-2199 test seam: while true, tee-status is never answered, as by a frozen source, so a test can freeze a
    /// handover's source after the target adopted its clients and before its tee is durable (P2-REGION-DEAD-HANDOVER).
    /// Null or false in production.
    /// </summary>
    public static volatile Func<bool> HoldTeeStatus;

    /// <summary>
    /// P1-CHR-03: answers true for a client whose controller rebinding must be suppressed, so the
    /// Partitioning.md §6.6 fallback can be proven to convert a would-be stuck character into a forced
    /// reconnect rather than a dead session. Read once per online player per repair sweep (1 Hz).
    /// </summary>
    public static volatile Func<ulong, bool> SuppressControlRebind;

    /// <summary>
    /// P1-CHR-SILENT (SE-2836): answers true for a client whose state packets must be recorded as naming no entity
    /// the server agrees it controls, the stuck-in-spectator state, so the control watchdog's client half can be
    /// proven to reconnect it. Read once per state packet. Null or false in production.
    /// </summary>
    public static volatile Func<ulong, bool> ForceClientSilent;

    /// <summary>
    /// #1270: runs on the World Authority's global-save thread after a save is written and before it is registered
    /// (generation, sequence). A bench that blocks here holds the save, and every answer waiting for it, out of the
    /// catalogue for as long as it wants, so a World Authority can be killed inside that window.
    /// </summary>
    public static volatile Action<uint, uint> BeforeGlobalSaveRegister;

    /// <summary>
    /// SE-2231: true while the World Authority proposes no accounting clock sample. Each sample the Registry takes is a
    /// commit of every pending row, about once a second, so a bench holds them to open the window in which a SIGKILL
    /// of the Gateway loses registered saves, as a stalled World Authority would.
    /// </summary>
    public static volatile Func<bool> AccountingClockHeld;

    /// <summary>
    /// SE-1124: runs on the control server's request thread before a switch target executes a respawn or a spawn preview
    /// (/cluster/respawn-execute), outside the game thread. A bench can split the medbay's partition here, between the
    /// Gateway's ownership check and the target's, or throw to have the target refuse the switch.
    /// </summary>
    public static volatile Action<ClusterRespawnExecution> BeforeRespawnExecute;

    /// <summary>
    /// SE-1189: runs on the source node's worker before it asks the Gateway to switch a dead client for a spawn preview,
    /// after the client's view was detached. A bench can hold the request here while the medbay's partition is split away,
    /// or throw to stand for a Gateway that refuses the switch before it moves the client's backend.
    /// </summary>
    public static volatile Action<ClusterRespawnExecution> BeforeSwitchPost;

    /// <summary>
    /// SE-1199: asked on the game thread before a node takes back a client whose switch failed, with the switch's operation
    /// id. A reason returned here fails that restore, so a bench can reach the last resort that ends the client's session.
    /// </summary>
    public static volatile Func<Guid, string> RestoreFault;

    /// <summary>
    /// SE-1201: answers true for a client whose spawn preview switch the source skips (logged skipped=bench), so a lane
    /// can keep an unspawned client on the node it routed it to without taking it through the switch at all. Read on
    /// the game thread each time the client's medical screen previews a remote spawn point.
    /// </summary>
    public static volatile Func<ulong, bool> HoldPreviewSwitch;

    private static volatile Action m_servicesInstalled;
    private static volatile bool m_servicesWereInstalled;

    /// <summary>
    /// Runs <paramref name="handler"/> on the game thread at the end of ClusterRuntime's service
    /// installs, the first moment <c>MySession.Static</c> and <c>MyAPIUtilities.Static</c> exist. The
    /// test plugin installs there what a mod would install (ModChannelTestHarness); plugin Init is too
    /// early.
    /// </summary>
    /// <remarks>
    /// Latched, not a plain event, because the two start paths order the plugins differently. Preloaded
    /// (the normal path) the runtime starts on <c>DedicatedServer.Run</c>, after every plugin Init, so a
    /// subscription in Init is in time. On the late-start fallback in ClusterPluginHost, the runtime
    /// starts inside the CLUSTER plugin's Init - which runs first, since the test plugin declares it as
    /// a dependency - and a plain event would have been raised before the handler existed, leaving the
    /// mod-channel harness silently uninstalled. Registering after the fact runs the handler at once.
    /// </remarks>
    public static void OnServicesInstalled(Action handler)
    {
        if (handler == null)
            throw new ArgumentNullException(nameof(handler));
        lock (typeof(ClusterSeams))
        {
            m_servicesInstalled += handler;
            if (!m_servicesWereInstalled)
                return;
        }
        handler();
    }

    /// <summary>Raised by ClusterRuntime once, when its services are installed.</summary>
    internal static void RaiseServicesInstalled()
    {
        Action handlers;
        lock (typeof(ClusterSeams))
        {
            m_servicesWereInstalled = true;
            handlers = m_servicesInstalled;
        }
        handlers?.Invoke();
    }
}
