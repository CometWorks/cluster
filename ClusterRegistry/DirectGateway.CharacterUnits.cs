using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClusterProtocol;

namespace ClusterRegistry;

/// <summary>
/// SE-2940, SE-2861: the client follows its body when a unit it sits in or stands on flips to another node.
///
/// At T the unit's owner sends every body aboard with the final state (a pilot rides in its seat's builder, a standing
/// body is taken over separately) and posts a follow per body here. Once the Registry's row names the flip's target
/// as the unit's owner (the target started), the Gateway takes the client's view from the source
/// (<c>/cluster/character-release</c>), brings a standing body over (<c>/cluster/character-arrive</c>), takes the
/// target's network ids of the body (<c>/cluster/character-bind</c>), switches the session and has the target adopt
/// the client, and lets the source drop what it kept of the body
/// (<c>/cluster/character-drop</c>). A body whose player is offline moves the same way, without the switch. If the
/// source resumes the unit instead (the target never started), the follow ends and the source keeps the body. The
/// CharacterUnits model checks the rules (Models/CharacterUnits: Stop, Start, Resume, Switch, MarkSent).
/// </summary>
internal sealed partial class DirectGateway
{
    private sealed record CharacterFollow(
        ulong Client,
        string Source,
        string Target,
        long Unit,
        long Grant,
        DateTime Since,
        bool Retry = false
    );

    private readonly ConcurrentDictionary<ulong, CharacterFollow> _characterFollows = new();
    private long _characterFollowsDone,
        _characterFollowsResumed,
        _characterFollowsFailed;
    private readonly ConcurrentQueue<object> _characterFollowLog = new();

    /// <summary>How long a follow waits for the flip's target to start before it gives up (the source resumes the unit
    /// by then, or the reconnect path picks the client up).</summary>
    internal static TimeSpan CharacterFollowWait = TimeSpan.FromSeconds(30);

    private void HandleCharacterUnits(HttpListenerContext context, string path)
    {
        GatewayRegistry registry = _registry!;
        string tail = path.Substring("/registry/character-units".Length)
            .Trim('/')
            .ToLowerInvariant();
        switch (tail, context.Request.HttpMethod)
        {
            case ("", "GET"):
                WriteJson(
                    context,
                    200,
                    new
                    {
                        rows = registry
                            .CharacterUnits()
                            .ToDictionary(
                                x => x.Key.ToString(CultureInfo.InvariantCulture),
                                x => x.Value
                            ),
                        places = registry.CharacterPlaces(),
                        saves = registry.CharacterSaveSizes(),
                        follows = _characterFollows.Values.ToArray(),
                        done = Interlocked.Read(ref _characterFollowsDone),
                        resumed = Interlocked.Read(ref _characterFollowsResumed),
                        failed = Interlocked.Read(ref _characterFollowsFailed),
                        recent = _characterFollowLog.ToArray(),
                    }
                );
                return;
            case ("follow", "POST"):
            {
                var follow = new CharacterFollow(
                    ulong.Parse(Required(context, "client"), CultureInfo.InvariantCulture),
                    Required(context, "source"),
                    Required(context, "target"),
                    long.Parse(Required(context, "unit"), CultureInfo.InvariantCulture),
                    long.Parse(Required(context, "grant"), CultureInfo.InvariantCulture),
                    DateTime.UtcNow
                );
                // The source asks again for a body it still marks as sent: when it was sent, and whether seated.
                bool started = long.TryParse(
                    context.Request.QueryString["sent"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long sentAt
                )
                    ? RetryFollow(follow, sentAt, context.Request.QueryString["seated"] == "true")
                    : StartFollow(follow, FollowBody, next: true);
                WriteJson(context, 202, new { started });
                return;
            }
            case ("reset", "POST"):
            {
                // The last resort for a client its row locks out (SE-2947).
                ulong client = ulong.Parse(
                    Required(context, "client"),
                    CultureInfo.InvariantCulture
                );
                CharacterUnitRow? dropped = registry.ResetCharacterRow(client);
                _characterAwaySince.TryRemove(client, out _);
                WriteJson(context, 200, new { client, dropped });
                return;
            }
            default:
                WriteJson(context, 404, new { error = "unknown character-units route" });
                return;
        }
    }

    /// <summary>SE-2943: the body moves whose node calls are under way: sends and hops of a body alone, loads of a saved
    /// body, the carry of a flip's follow. A maintenance pause waits until none is left (ReadyToResume).</summary>
    private int _bodyMoves;

    /// <summary>SE-2943: counts a body move in before its first node call, and waits while a maintenance pause holds. A
    /// held game thread still runs the node's control calls, so a move would carry a body while the world is paused.
    /// The count goes up before the pause is read: either the pause sees the move or the move sees the pause.</summary>
    private async Task BeginBodyMove()
    {
        while (true)
        {
            Interlocked.Increment(ref _bodyMoves);
            if (_registry?.MaintenanceId == null)
                return;
            Interlocked.Decrement(ref _bodyMoves);
            await Task.Delay(250);
        }
    }

    private void EndBodyMove() => Interlocked.Decrement(ref _bodyMoves);

    /// <summary>SE-3007: per client, the follow its source asked for while another one still ran: the unit moved on before
    /// the client had arrived. The newest counts. Changed together with <see cref="_characterFollows"/>, under
    /// <see cref="_followLock"/>.</summary>
    private readonly ConcurrentDictionary<ulong, CharacterFollow> _nextFollows = new();
    private readonly object _followLock = new();

    /// <param name="next">Runs right after the follow that is under way, if there is one.</param>
    private bool StartFollow(
        CharacterFollow follow,
        Func<CharacterFollow, Task> steps,
        bool next = false
    )
    {
        lock (_followLock)
            if (!_characterFollows.TryAdd(follow.Client, follow))
            {
                CharacterFollow running = _characterFollows[follow.Client];
                // A source repeats a call whose answer got lost.
                if (!next || (running.Unit, running.Grant) == (follow.Unit, follow.Grant))
                    return false;
                _nextFollows[follow.Client] = follow;
                return true;
            }
        _ = Task.Run(() => steps(follow));
        return true;
    }

    /// <summary>The follow is over, and the remembered one starts. False when there is none.</summary>
    private bool EndFollow(ulong client)
    {
        CharacterFollow? next;
        lock (_followLock)
        {
            _characterFollows.TryRemove(client, out _);
            if (_nextFollows.TryRemove(client, out next))
                _characterFollows[client] = next;
        }
        if (next == null)
            return false;
        _ = Task.Run(() => FollowBody(next));
        return true;
    }

    /// <summary>The flip is long over and its source still marks the body as sent: the follow failed or never started.
    /// The body goes to the unit's owner, or the source lets go of a copy another node has
    /// (<see cref="GatewayRegistry.PlaceOfSent"/>, Models/CharacterUnits SentSettles). False when there is nothing to do
    /// yet; the source asks again.</summary>
    private bool RetryFollow(CharacterFollow follow, long sentAt, bool seated)
    {
        if (
            _registry!.PlaceOfSent(follow.Client, follow.Source, follow.Unit, follow.Grant, sentAt)
            is not { } place
        )
            return false;
        // The final state brought a pilot to the target, but its session is still on the source: the follow moves it.
        bool switches =
            place.Elsewhere
            && seated
            && place.Node == follow.Target
            && SessionOn(follow.Client, follow.Source);
        follow = follow with
        {
            Target = place.Node ?? "",
            Grant = place.Epoch == 0 ? follow.Grant : place.Epoch,
            Retry = true,
        };
        if (place.Node != null && (!place.Elsewhere || switches))
            return StartFollow(follow, FollowBody);
        // Neither side of an offline unit holds a standing body but the source. A pilot is in the unit's save.
        return StartFollow(follow, x => SettleSent(x, keep: place.Node == null && !seated));
    }

    private bool SessionOn(ulong client, string name) =>
        _clients.TryGetValue(client, out ClientSession? session)
        && _registry!.Nodes().FirstOrDefault(x => x.Node == name) is { } node
        && session.BackendEndpoint.Equals(BackendOf(node));

    /// <summary>Ends the source's mark of a body no follow will take: the source keeps the body, or closes its copy after
    /// the lethal hit it took went to the node that has the body.</summary>
    private async Task SettleSent(CharacterFollow follow, bool keep)
    {
        string outcome = "failed";
        bool moving = false;
        try
        {
            await BeginBodyMove();
            moving = true;
            NodeRegistration source = ControlNode(_registry!, follow.Source, closed: true);
            if (!keep && follow.Target != "")
            {
                JsonElement released = await PostNode(
                    source,
                    $"character-release?client={follow.Client}&online=false&settle=true",
                    null
                );
                await CarryDeath(
                    follow.Client,
                    released,
                    ControlNode(_registry!, follow.Target, closed: true)
                );
            }
            outcome = keep ? "keep" : "drop";
            await PostNode(source, $"character-{outcome}?client={follow.Client}", null);
        }
        catch (Exception failure)
        {
            // The source asks again.
            outcome += ": " + failure.Message;
        }
        finally
        {
            if (moving)
                EndBodyMove();
            EndFollow(follow.Client);
            Console.WriteLine(
                $"Character of client {follow.Client}: still sent from {follow.Source} with unit {follow.Unit}, the body is "
                    + (
                        keep ? "on no other node"
                        : follow.Target == "" ? "in the unit's save"
                        : "on " + follow.Target
                    )
                    + $"; {outcome}"
            );
        }
    }

    /// <summary>SE-2966: the body took a lethal hit on the source after T. It dies on the target, which must know before
    /// the body or its session arrives.</summary>
    private async Task CarryDeath(ulong client, JsonElement released, NodeRegistration target)
    {
        if (
            released.TryGetProperty("death", out JsonElement death)
            && death.ValueKind == JsonValueKind.String
        )
            await PostNode(target, $"character-die?client={client}&{death.GetString()}", null);
    }

    /// <summary>SE-3032: brings a dormant target up to its full frame rate while the player still plays on the source.
    /// A flip's target holds the unit and runs at the full rate already. A target that doesn't answer (one from before
    /// this route) only costs the player a longer wait for the body.</summary>
    private async Task WakeTarget(CharacterFollow follow)
    {
        if (!SessionOn(follow.Client, follow.Source))
            return;
        try
        {
            await PostNode(
                    ControlNode(_registry!, follow.Target),
                    $"character-wake?client={follow.Client}",
                    null
                )
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception failure)
        {
            Console.WriteLine(
                $"Character of client {follow.Client}: {follow.Target} was not woken before the move: {failure.Message}"
            );
        }
    }

    /// <summary>What each node last answered to "do you take over what a client keeps", and in which epoch.</summary>
    private readonly ConcurrentDictionary<
        string,
        (long Epoch, bool Keeps, bool Small)
    > _keepsViews = new();

    /// <summary>SE-3241: the node reads a view that isn't Base64. It said so with the answer whether it keeps views.</summary>
    private bool TakesSmallViews(NodeRegistration node) =>
        _keepsViews.TryGetValue(node.Node, out var known)
        && known.Epoch == node.Epoch
        && known.Small;

    /// <summary>How long a target that has never answered is asked: the player is still served by the old node, or waits
    /// for the same target anyway.</summary>
    internal static TimeSpan KeepsViewsPatience = TimeSpan.FromSeconds(20);

    /// <summary>SE-3007: whether the node takes over what a client keeps (the node's KeptView), and why not. One from
    /// before it and one with the key off don't, and the source clears the client's view. One that stands still, such as a
    /// spare that builds all that comes at a swap, does what it said before (SE-3139: a player lost 152 grids and bodies
    /// that way). Silence alone is no answer (SE-3168): it is asked again until it says something.</summary>
    private async Task<(bool Keeps, string? Why)> KeepsViews(
        GatewayRegistry registry,
        string target
    )
    {
        var asking = Stopwatch.StartNew();
        string silent;
        do
        {
            try
            {
                // In here: a target that is gone must not throw before FollowBody's try, or the follow never ends.
                NodeRegistration node = ControlNode(registry, target);
                try
                {
                    return await AskKeepsViews(node).WaitAsync(TimeSpan.FromSeconds(1))
                        ? (true, null)
                        : (false, "it said no");
                }
                catch (Exception failure)
                {
                    if (
                        _keepsViews.TryGetValue(node.Node, out var known)
                        && known.Epoch == node.Epoch
                    )
                        return (known.Keeps, known.Keeps ? null : "it said no before");
                    silent = failure.Message;
                }
            }
            catch (InvalidOperationException gone)
            {
                silent = gone.Message;
                break;
            }
            await Task.Delay(100);
        } while (asking.Elapsed < KeepsViewsPatience);
        Console.WriteLine(
            $"WARNING: {target} hasn't said in {asking.ElapsedMilliseconds} ms whether it takes over views ({silent}): a client that goes there now loses its view"
        );
        return (false, "no answer: " + silent);
    }

    private async Task<bool> AskKeepsViews(NodeRegistration node)
    {
        using HttpResponseMessage answer = await _http.GetAsync(
            node.ControlEndpoint!.TrimEnd('/') + "/cluster/keep-view"
        );
        if (answer.StatusCode == HttpStatusCode.NotFound)
        {
            _keepsViews[node.Node] = (node.Epoch, false, false);
            return false;
        }
        using JsonDocument said = JsonDocument.Parse(
            await answer.EnsureSuccessStatusCode().Content.ReadAsStringAsync()
        );
        bool keeps = said.RootElement.GetProperty("keeps").GetBoolean();
        // wire: older nodes send no smallViews.
        bool small =
            said.RootElement.TryGetProperty("smallViews", out JsonElement reads)
            && reads.GetBoolean();
        _keepsViews[node.Node] = (node.Epoch, keeps, small);
        return keeps;
    }

    /// <summary>Asks each node that hasn't answered in its epoch, spares too: before anyone goes there.</summary>
    private Task LearnWhoKeepsViews() =>
        Task.WhenAll(
            (_registry?.Nodes() ?? [])
                .Where(node =>
                    node.Role == NodeRole.Regular
                    && node.State == NodeState.Active
                    && !string.IsNullOrEmpty(node.ControlEndpoint)
                    && !(
                        _keepsViews.TryGetValue(node.Node, out var known)
                        && known.Epoch == node.Epoch
                    )
                )
                .Select(async node =>
                {
                    try
                    {
                        await AskKeepsViews(node).WaitAsync(KeepWarmInterval);
                    }
                    // It starts or stands still: asked again the next time.
                    catch (Exception) { }
                })
        );

    private async Task FollowBody(CharacterFollow follow)
    {
        GatewayRegistry registry = _registry!;
        var watch = Stopwatch.StartNew();
        string outcome = "failed";
        long startedMs = -1,
            switchedMs = -1;
        // When each step of the switch was done, all from the start of the follow. A failed switch shows the ones it got to.
        var steps = new StringBuilder();
        // A hop the target never got a body of: the source keeps the body if the hop fails.
        bool hopKept = follow.Grant < 0;
        var arrived = new StrongBox<bool>();
        // SE-3167: the session whose view the follow took. One the client opened since then isn't the follow's to end.
        var carried = new StrongBox<ClientSession?>();
        // SE-2985: a session already on the target has nothing to follow, so a failure leaves it alone. Asked before the
        // move: a switch that fails halfway may name the target as well.
        bool there = SessionOn(follow.Client, follow.Target);
        bool moving = false;
        // The wait for the target's start leaves out a maintenance pause: no unit starts while it holds.
        var waiting = new Stopwatch();
        // CharacterUnits HoldSendJoin: a join waits from here until the target reports the body.
        if (hopKept)
            registry.CharacterMoveStarted(follow.Client);
        // Asked while the unit's start is waited for, so it costs the player nothing.
        Task<(bool, string?)> keeps = KeepsViews(registry, follow.Target);
        try
        {
            // A hop: the source keeps the session of the body as sent from now on, as at a flip's T.
            if (follow.Grant < 0)
            {
                await keeps;
                await BeginBodyMove();
                moving = true;
                await WakeTarget(follow);
                try
                {
                    await PostNode(
                        ControlNode(registry, follow.Source),
                        $"character-hop?client={follow.Client}&target={follow.Target}",
                        null
                    );
                }
                // SE-2974: the body sat down, died or left before the hop, and nothing changed. The session is with it,
                // or ReconnectSessionsAwayFromCharacter finds it elsewhere.
                catch (InvalidOperationException refusal)
                    when (refusal.Message.Contains("answered 409", StringComparison.Ordinal))
                {
                    outcome = "refused";
                    _hopRefused[follow.Client] = DateTime.UtcNow;
                    return;
                }
            }
            // Start: the target reports the unit in role sim at the grant's epoch, which commits the grant.
            while (follow.Grant >= 0)
            {
                UnitRow? row = registry.UnitOwner(follow.Unit);
                if (row != null && row.Owner.Node == follow.Target && row.Epoch >= follow.Grant)
                    break;
                // SE-3007: it started and docked before this look. Resuming would leave the client on the source, where
                // nothing is left to control. A repeated follow knows already that the body is on the target.
                if (
                    row == null
                    && (
                        follow.Retry
                        || registry.EndedAfterMove(follow.Unit, follow.Target, follow.Grant)
                    )
                )
                    break;
                // It went on to a third node before this look: the body goes straight there.
                if (
                    row is { Grant: null, Offline: false }
                    && row.Epoch > follow.Grant
                    && row.Owner.Node != follow.Source
                )
                {
                    follow = follow with { Target = row.Owner.Node, Grant = row.Epoch };
                    keeps = KeepsViews(registry, follow.Target);
                    break;
                }
                // Resume: the target never started, and the source keeps the unit and the body.
                if (
                    row == null
                    || row.Owner.Node == follow.Source
                        && row.Epoch > follow.Grant
                        && row.Grant == null
                )
                {
                    outcome = "resumed";
                    Interlocked.Increment(ref _characterFollowsResumed);
                    return;
                }
                if (registry.MaintenanceId != null)
                    waiting.Stop();
                else
                    waiting.Start();
                if (waiting.Elapsed > CharacterFollowWait)
                    throw new TimeoutException(
                        $"unit {follow.Unit} did not start on {follow.Target} within {CharacterFollowWait.TotalSeconds:F0} s"
                    );
                await Task.Delay(50);
            }
            _hopRefused.TryRemove(follow.Client, out _);
            startedMs = watch.ElapsedMilliseconds;
            if (!moving)
            {
                await BeginBodyMove();
                moving = true;
            }
            (outcome, switchedMs) = await CarryBody(follow, watch, arrived, keeps, steps, carried);
            // A hop whose body sat down or died on the source meanwhile: the source keeps it and the session.
            if (outcome == "kept")
                return;
            Interlocked.Increment(ref _characterFollowsDone);
        }
        catch (Exception failure)
        {
            bool movedOn =
                _clients.TryGetValue(follow.Client, out ClientSession? kept)
                && kept.UnadoptedView != null;
            if (movedOn)
                outcome = "moved-on";
            else
                Interlocked.Increment(ref _characterFollowsFailed);
            // Once the target has the body, even a refused adoption must end the source's Transit reports.
            if (arrived.Value || hopKept)
            {
                string cleanup = arrived.Value
                    ? $"character-drop?client={follow.Client}"
                    : $"character-hop?client={follow.Client}&cancel=true";
                try
                {
                    await PostNode(
                        ControlNode(registry, follow.Source, closed: true),
                        cleanup,
                        null
                    );
                    if (arrived.Value && follow.Grant > 0)
                        registry.SettleCarrierFollow(
                            follow.Client,
                            follow.Unit,
                            follow.Grant,
                            follow.Source,
                            follow.Target
                        );
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(
                        $"Character follow of client {follow.Client}: {cleanup} on {follow.Source} failed: {error.Message}"
                    );
                }
            }
            Console.Error.WriteLine(
                $"Character follow of client {follow.Client} with unit {follow.Unit} {follow.Source} -> {follow.Target} failed: {failure.Message}"
            );
            // The client's route is its row, which the node holding the body reports: a reconnect lands there.
            if (
                !there
                && !movedOn
                && (!follow.Retry || SessionOn(follow.Client, follow.Source))
                && _clients.TryGetValue(follow.Client, out ClientSession? stranded)
                && (carried.Value == null || ReferenceEquals(carried.Value, stranded))
            )
                ForceReconnect(
                    stranded,
                    $"its body followed unit {follow.Unit} to {follow.Target}"
                );
        }
        finally
        {
            if (moving)
                EndBodyMove();
            if (hopKept)
                registry.CharacterMoveEnded(follow.Client, arrived.Value ? follow.Target : null);
            _characterFollowLog.Enqueue(
                new
                {
                    follow.Client,
                    follow.Unit,
                    follow.Source,
                    follow.Target,
                    outcome,
                    startedMs,
                    switchedMs,
                    totalMs = watch.ElapsedMilliseconds,
                }
            );
            while (_characterFollowLog.Count > 50)
                _characterFollowLog.TryDequeue(out _);
            Console.WriteLine(
                $"character_follow client={follow.Client} unit={follow.Unit} {follow.Source}->{follow.Target} outcome={outcome} startedMs={startedMs} switchedMs={switchedMs} totalMs={watch.ElapsedMilliseconds}{steps}"
            );
            // A client whose view is still on its way needs another follow, or it starts over.
            if (
                !EndFollow(follow.Client)
                && _clients.TryGetValue(follow.Client, out ClientSession? between)
                && between.UnadoptedView != null
            )
                ForceReconnect(between, $"its body went on from {follow.Target} before it arrived");
        }
    }

    /// <summary>The steps of a follow once the body may go (SE-2940), shared by the flip's follow and SE-2943's send of a
    /// body alone: the source lets the client go and hands over a standing body, the target takes the body and binds the
    /// client's view, the session switches, the source drops what it kept. <paramref name="arrived"/>, when given, turns
    /// true once the target holds the body. Answers the outcome and when the session switched.
    /// SE-3167: only the session whose view was taken switches (<paramref name="carried"/>). When it ends meanwhile, the body
    /// goes on alone, as an offline player's does, and the client's next session joins where the body is.</summary>
    private async Task<(string Outcome, long SwitchedMs)> CarryBody(
        CharacterFollow follow,
        Stopwatch watch,
        StrongBox<bool>? arrived,
        Task<(bool Keeps, string? Why)>? keepsViews = null,
        StringBuilder? steps = null,
        StrongBox<ClientSession?>? carried = null
    )
    {
        GatewayRegistry registry = _registry!;
        long switchedMs = -1;
        void Done(string step) => steps?.Append($" {step}Ms={watch.ElapsedMilliseconds}");
        // SE-2943: a source closed meanwhile still runs until it is Empty, and lets the body go.
        NodeRegistration source = ControlNode(registry, follow.Source, closed: true);
        NodeRegistration target = ControlNode(registry, follow.Target);
        ClientSession? Connected() =>
            _clients.TryGetValue(follow.Client, out ClientSession? current)
            && current.Client != null
                ? current
                : null;
        ClientSession? session = Connected();
        // A body alone (a hop, grant -1, or a send, unit 0): the source refuses its release when the body sat down,
        // died or rides a flip meanwhile, and keeps it and the session.
        bool alone = follow.Grant < 0 || follow.Unit == 0;
        (bool keep, string? cleared) =
            session == null
                ? (false, "no client")
                : await (keepsViews ?? KeepsViews(registry, follow.Target));
        // The target may take a while to answer. Nothing of the client was touched before this.
        if (session != null)
            session = Connected();
        if (carried != null)
            carried.Value = session;
        if (session != null)
            steps?.Append(keep ? " view=kept" : $" view=cleared why=\"{cleared}\"");
        // SE-3007: the client never arrived at the source: its view is still the one from the node before.
        PlayerView? unadopted =
            session == null ? null : Interlocked.Exchange(ref session.UnadoptedView, null);
        bool small = keep && TakesSmallViews(target);
        if (unadopted != null && (!keep || unadopted.Bytes != null && !small))
            throw new InvalidOperationException(
                $"{target.Node} doesn't take over the view the client has"
            );
        JsonElement released;
        byte[]? view;
        string? direct =
            small && unadopted == null && KeepsViewInRegion(source.Node, target.Node)
                ? Guid.NewGuid().ToString("N")
                : null;
        try
        {
            (released, view) = await FetchView(
                source,
                $"character-release?client={follow.Client}&online={(session != null && unadopted == null ? "true" : "false")}{(alone ? "&alone=true" : "")}{(keep ? "&keep=true" : "")}{(small ? "&small=true" : "")}{(direct == null ? "" : $"&to={Uri.EscapeDataString(target.Node)}&change={direct}")}"
            );
        }
        catch when (alone)
        {
            return ("kept", -1);
        }
        // wire: older nodes send no sent, and give the view.
        int sent = released.TryGetProperty("sent", out JsonElement bytes) ? bytes.GetInt32() : 0;
        PlayerView? state =
            view != null ? new PlayerView(null, view)
            : released.TryGetProperty("state", out JsonElement s)
            && s.ValueKind == JsonValueKind.String
                ? new PlayerView(s.GetString())
            : sent > 0 ? new PlayerView(null, Source: source, Change: direct)
            : unadopted;
        Done("released");
        if (state != null)
            steps?.Append(
                state.Source != null
                    ? $" viewBytes={sent} viewDirect=true"
                    : $" viewBytes={state.Bytes?.Length ?? state.Text!.Length}"
            );
        await CarryDeath(follow.Client, released, target);
        if (
            released.TryGetProperty("body", out JsonElement body)
            && body.ValueKind == JsonValueKind.String
        )
        {
            await PostNode(target, $"character-arrive?client={follow.Client}", body.GetString());
            if (arrived != null)
                arrived.Value = true;
        }
        else if (!alone && arrived != null)
            // A seated pilot arrived in the carrier's final state, before the release.
            arrived.Value = true;
        if (session != null && state != null)
            try
            {
                EnsureCurrentClientSession(session);
                string bind = $"character-bind?client={follow.Client}";
                if (keep)
                    // Only tells the target that the client's join is a move. The answer isn't waited for: between regions
                    // that is a round trip in which the player stands still. The adopt binds the state.
                    _ = PostNode(target, bind, "")
                        .ContinueWith(
                            x => Console.WriteLine($"{bind} failed: {x.Exception!.Message}"),
                            TaskContinuationOptions.OnlyOnFaulted
                        );
                else
                    state = new PlayerView(
                        (await PostNode(target, bind, state.Text)).GetProperty("state").GetString()
                    );
                Done("bound");
                await MoveSessionToBody(session, target, state, bind: keep, done: Done);
                switchedMs = watch.ElapsedMilliseconds;
            }
            catch (Exception ended) when (!IsCurrentClientSession(session))
            {
                Console.WriteLine(
                    $"Character follow of client {follow.Client}: its session ended before it switched to {follow.Target} ({ended.Message}); the body goes on alone"
                );
            }
        await DropCopy(follow, source, switched: switchedMs >= 0);
        return (switchedMs >= 0 ? "switched" : "moved", switchedMs);
    }

    /// <summary>SE-3135: the source lets go of its copy of the body. That may fail once the client has switched, when the
    /// source stands still for longer than a node call may take: the player is on the target already. The source asks
    /// again, and <see cref="RetryFollow"/> has the copy dropped.</summary>
    private async Task DropCopy(CharacterFollow follow, NodeRegistration source, bool switched)
    {
        try
        {
            await PostNode(source, $"character-drop?client={follow.Client}", null);
        }
        catch (Exception late) when (switched)
        {
            Console.Error.WriteLine(
                $"Character follow of client {follow.Client}: it is on {follow.Target}, and {follow.Source} still has its copy: {late.Message}"
            );
        }
    }

    /// <summary>The destination adopts the client with its body's handover state. For a dead player,
    /// take the view from the retiring node while holding the session's switch lock.</summary>
    private async Task MoveSessionToBody(
        ClientSession session,
        NodeRegistration target,
        PlayerView? state,
        NodeRegistration? deadSource = null,
        bool bind = false,
        Action<string>? done = null
    )
    {
        IPEndPoint backend = EndpointParser.Parse(
            target.Endpoint,
            DirectTransportConstants.DefaultPort
        );
        await session.SwitchLock.WaitAsync();
        bool started = false;
        bool healthy = true;
        string? respawn = null,
            preview = null;
        DateTime asked = DateTime.UtcNow;
        try
        {
            if (deadSource != null)
            {
                EnsureCurrentClientSession(session);
                if (!session.BackendEndpoint.Equals(BackendOf(deadSource)))
                    return;
                JsonElement left = await PostNode(
                    deadSource,
                    $"character-bodyless?client={session.ClientId}",
                    null
                );
                state = new PlayerView(left.GetProperty("state").GetString());
                // The respawn the player already chose goes on at the target. wire: older nodes send none.
                if (left.TryGetProperty("respawn", out JsonElement chosen))
                    respawn = chosen.GetString();
                // So does the preview of the medical room selected on its respawn screen.
                if (left.TryGetProperty("preview", out JsonElement selected))
                    preview = selected.GetString();
            }
            ArgumentNullException.ThrowIfNull(state);
            lock (session.RelayLock)
            {
                started = true;
                session.SwitchingBackend = true;
                // SE-3098: a dead player's client gets the source's last removals at once. Held until the switch ends,
                // they can leave it a grid that its respawn screen then doesn't ask for. Its packets are held from the
                // detach on: the acknowledgment comes after the removals, and the target is attached after it.
                session.BufferServerPackets =
                    deadSource == null || session.Link?.Endpoint.Equals(backend) != false;
                session.SuppressJoinMessages = true;
                session.RegistryRoute = null;
                session.RegistryRouteValidated = false;
            }
            SwitchBackend(
                session,
                backend,
                out _,
                done: step =>
                {
                    if (step == "detached")
                        lock (session.RelayLock)
                            session.BufferServerPackets = true;
                    done?.Invoke(step);
                }
            );
            if (deadSource != null)
                try
                {
                    (string? room, string? pressed) = await LateRoom(deadSource, session.ClientId);
                    preview = room ?? preview;
                    respawn = pressed ?? respawn;
                }
                catch (Exception e)
                {
                    // The source took the room with it. An older node has no such route.
                    string? passed = RoomSince(session, asked - RoomSlack);
                    Console.WriteLine(
                        $"Client {session.ClientId}: no answer from {deadSource.Node} about a room selected late{(passed == null ? "" : ", it goes on with the one the client asked for")}: {e.Message}"
                    );
                    preview = passed ?? preview;
                }
            AttachBackend(session);
            // SE-3241: the target holds a view that is sent as bytes, under this name, and adopts the client once for it.
            string? change =
                state.Change ?? (state.Bytes == null ? null : Guid.NewGuid().ToString("N"));
            bool held = state.Source != null,
                lost = false;
            // From its first answer on: sending the view has a limit of its own.
            Stopwatch? asking = null;
            bool AsksOn() =>
                (asking ??= Stopwatch.StartNew()).Elapsed < AdoptReadyLimit - 1.5 * AdoptReadyWait;
            while (true)
                try
                {
                    await AskAdoption(
                        session,
                        target,
                        $"adopt-ready?client={session.ClientId}&adopt=true&waitMs={(long)AdoptReadyWait.TotalMilliseconds}"
                            + (bind ? "&bind=true" : "")
                            + (respawn == null ? "" : "&respawn=" + Uri.EscapeDataString(respawn))
                            + (preview == null ? "" : "&preview=" + Uri.EscapeDataString(preview))
                            + (change == null ? "" : "&change=" + change)
                            + (held ? "&held=true" : ""),
                        held ? null : state
                    );
                    break;
                }
                // Nothing was adopted: the target answers this before it begins.
                catch (InvalidOperationException notReady)
                    when (notReady.Message.Contains("answered 503", StringComparison.Ordinal)
                        && (deadSource != null || !_nextFollows.ContainsKey(session.ClientId))
                        && AsksOn()
                    )
                {
                    held = change != null;
                }
                // The answer was lost, once: the target knows whether it has adopted the client.
                catch (HttpRequestException) when (change != null && !lost)
                {
                    held = lost = true;
                }
                catch (InvalidOperationException gone)
                    when (held && gone.Message.Contains("answered 410", StringComparison.Ordinal))
                {
                    held = false;
                    state = await InHand(state, session.ClientId);
                }
                catch (InvalidOperationException notReady)
                    when (notReady.Message.Contains("answered 503", StringComparison.Ordinal)
                        && deadSource == null
                        && _nextFollows.ContainsKey(session.ClientId)
                    )
                {
                    // The body left the target again. The next follow takes the view along.
                    session.UnadoptedView = await InHand(state, session.ClientId);
                    throw;
                }
        }
        finally
        {
            try
            {
                healthy =
                    !started
                    || FinishSwitching(
                        session,
                        () =>
                        {
                            if (RouteHealthy(session))
                            {
                                FlushClientBacklog(session);
                                FlushServerBacklog(session);
                            }
                            session.BufferServerPackets = false;
                        }
                    );
            }
            finally
            {
                session.SwitchLock.Release();
            }
            if (!healthy)
                session.Client?.Disconnect();
        }
    }

    /// <summary>SE-3167: per client, the session for which a node is asked to adopt the client just now.</summary>
    private readonly ConcurrentDictionary<ulong, ClientSession> _adoptionAsks = new();

    /// <summary>The node adopts whichever session of the client it has, and then sends it nothing the state says it
    /// already got. So the session is checked before each request, and a join waits for the one under way
    /// (<see cref="RouteOfJoin"/>): a client that came back would stay without a character.</summary>
    private async Task AskAdoption(
        ClientSession session,
        NodeRegistration target,
        string request,
        PlayerView? state
    )
    {
        _adoptionAsks[session.ClientId] = session;
        try
        {
            EnsureCurrentClientSession(session);
            if (state?.Bytes is { } view)
                // Again and again, for the target takes the client's join for a move only for a while after it.
                await SendView(target, request, view, $"character-bind?client={session.ClientId}");
            else
                await PostNode(target, request, state?.Text);
        }
        finally
        {
            _adoptionAsks.TryRemove(new(session.ClientId, session));
        }
    }

    /// <summary>Where a joining client goes (<see cref="GatewayRegistry.ResolveClientRoute"/>).</summary>
    private ClientRoute? RouteOfJoin(ulong client) =>
        _adoptionAsks.ContainsKey(client)
            ? throw new RegistryBusyException(
                $"Client {client}: a node is still asked to take over its last session"
            )
            : _registry?.ResolveClientRoute(client);

    /// <summary>How long a dead player's switch waits for <see cref="LateRoom"/>: its client is held meanwhile.</summary>
    private static readonly TimeSpan LateRoomWait = TimeSpan.FromSeconds(2);

    /// <summary>SE-3098: the medical room a dead player selected after <paramref name="source"/> let it go and before
    /// the Gateway held its packets. The source has them all: it acknowledged the detach, which came after them. With
    /// it comes the respawn the player asked for in that time. Null for none; throws when the source doesn't answer.</summary>
    private async Task<(string? Room, string? Respawn)> LateRoom(
        NodeRegistration source,
        ulong client
    )
    {
        JsonElement late = await PostNode(source, $"character-late-room?client={client}", null)
            .WaitAsync(LateRoomWait);
        // wire: older nodes send no respawn.
        return (
            late.TryGetProperty("preview", out JsonElement room) ? room.GetString() : null,
            late.TryGetProperty("respawn", out JsonElement respawn) ? respawn.GetString() : null
        );
    }

    /// <summary>A request this much older than the switch may have reached the source after it let the client go.</summary>
    private static readonly TimeSpan RoomSlack = TimeSpan.FromSeconds(1);

    /// <summary>SE-3104: the medical room a client asked its node for last, in the nodes' form. The game asks once, and the
    /// node that got the request may be gone (<see cref="MoveSessionToBody"/>).</summary>
    internal sealed record AskedRoom(ReplicationRequest Request, DateTime At);

    private static void NoteRoom(ClientSession session, ReplicationRequest asked)
    {
        if (asked.Add && asked.Medical != 0)
            session.Room = new AskedRoom(asked, DateTime.UtcNow);
        else if (!asked.Add && session.Room?.Request.Entity == asked.Entity)
            session.Room = null;
    }

    private static string? RoomSince(ClientSession session, DateTime since) =>
        session.Room is { } room && room.At >= since
            ? JsonSerializer.Serialize(
                new
                {
                    room.Request.Entity,
                    room.Request.Medical,
                    room.Request.Flags,
                }
            )
            : null;

    private static NodeRegistration ControlNode(
        GatewayRegistry registry,
        string node,
        bool closed = false
    ) =>
        registry
            .Nodes()
            .FirstOrDefault(x =>
                x.Node == node
                && (x.State == NodeState.Active || closed && x.State == NodeState.Closed)
            )
            is { ControlEndpoint: { Length: > 0 } } found
            ? found
            : throw new InvalidOperationException($"node {node} is not active");

    /// <summary>What a switch off a closing node does with a client's session (SE-2943).</summary>
    internal enum CloseSwitch
    {
        /// <summary>No living body on the node: the session switches to the drain's target, as before.</summary>
        Switch,

        /// <summary>The body moves already, or goes with the unit it is aboard: the session follows it.</summary>
        Stay,

        /// <summary>A body alone on the node: the Gateway sends it, and the session follows.</summary>
        SendBody,
    }

    /// <summary>
    /// SE-2943: a session leaves a closing node with its body, never without it. Since SE-2940 no player is a partition
    /// member, so every client went through the switch of the unpartitioned ones (<see cref="SwitchClientsOff"/>),
    /// which put the session on the drain's target and left the body aboard its station on the closing node: the row
    /// stayed on the Closed epoch, the target never connected the player, and the client was force-reconnected to the
    /// main menu (smoke deploy 2026-12-20, rotation of local-node-0). Now a body aboard a unit the node simulates goes
    /// with the unit's drain (the session follows the flip), a body alone by the Gateway's send, and a move under way
    /// (a follow, a send, a body in a flip's final state) is left to finish.
    /// </summary>
    internal static CloseSwitch CloseSwitchOf(
        CharacterUnitRow? row,
        UnitRow? carrier,
        string node,
        long epoch,
        bool moving
    )
    {
        if (moving)
            return CloseSwitch.Stay;
        if (
            row == null
            || row.Dead
            || row.Character == 0
            || row.Node != node
            || row.NodeEpoch != epoch
        )
            return CloseSwitch.Switch;
        if (row.Transit)
            return CloseSwitch.Stay;
        if (row.Carrier == 0)
            return CloseSwitch.SendBody;
        return carrier is { Offline: false } && carrier.Owner.Node == node
            ? CloseSwitch.Stay
            : CloseSwitch.Switch;
    }

    /// <summary>SE-2943: true when <paramref name="session"/> stays on the closing <paramref name="source"/> with its body
    /// (<see cref="CloseSwitchOf"/>); a body alone is sent to <paramref name="target"/>, the drain's receiver.</summary>
    private bool StaysWithBody(ClientSession session, NodeRegistration source, string target)
    {
        GatewayRegistry registry = _registry!;
        ulong client = session.ClientId;
        CharacterUnitRow? row = registry.CharacterUnitOf(client);
        UnitRow? carrier = row is { Carrier: not 0 } ? registry.UnitOwner(row.Carrier) : null;
        switch (
            CloseSwitchOf(
                row,
                carrier,
                source.Node,
                source.Epoch,
                _characterFollows.ContainsKey(client)
            )
        )
        {
            case CloseSwitch.Switch:
                return false;
            case CloseSwitch.SendBody:
                bool sent = SendBodyAlone(
                    client,
                    source.Node,
                    target,
                    $"its node {source.Node} closes"
                );
                Console.WriteLine(
                    $"Client {client} stays on closing node {source.Node} with its body alone"
                        + (sent ? $", which the Gateway sends to {target}" : ", whose send waits")
                );
                return true;
            default:
                Console.WriteLine(
                    $"Client {client} stays on closing node {source.Node} with its body: "
                        + (
                            row is { Carrier: not 0, Transit: false }
                            && !_characterFollows.ContainsKey(client)
                                ? $"aboard unit {row.Carrier}, which the drain moves"
                                : "its move is under way"
                        )
                );
                return true;
        }
    }

    /// <summary>SE-2943: the moves of bodies off <paramref name="node"/> still under way: the Gateway's follows and sends
    /// from it, and bodies it reports in a flip's final state. A retiring node waits for them before it closes; closed
    /// under a follow, the follow lost its source and force-reconnected the client.</summary>
    private int BodyMovesFrom(GatewayRegistry registry, string node) =>
        _characterFollows.Values.Count(x => x.Source == node)
        + registry.CharacterUnits().Values.Count(x => x.Node == node && x.Transit && !x.Dead);

    /// <summary>
    /// SE-2943: what keeps retiring <paramref name="node"/> from closing, null when nothing does:
    /// <list type="bullet">
    /// <item>what the maintenance pause waits for on it (<see cref="GatewayRegistry.Working"/>): a unit it owns or is
    /// granted, a living body it holds, aboard or alone;</item>
    /// <item>a body move off it under way (<see cref="BodyMovesFrom"/>);</item>
    /// <item>the session of a client with a living body, wherever the body is: a body that went with its carrier's flip
    /// while the session is still here is a follow on its way. The node's follow request can reach the Gateway after
    /// the flip committed and the body's row moved on, so neither a unit row nor a follow named the node, it closed,
    /// and the follow's next call to it was refused: the client was force-reconnected (SE-2946's rotate run on nas).</item>
    /// </list>
    /// A session without a living body (the respawn screen) does not hold the node: the close switches it to the
    /// receiver (SwitchClientsOff).
    /// </summary>
    private string? RetiringNodeHolds(GatewayRegistry registry, string node)
    {
        if (registry.Working(node))
            return "units or bodies";
        if (BodyMovesFrom(registry, node) is > 0 and int moves)
            return $"{moves} body move(s)";
        if (registry.Nodes().FirstOrDefault(x => x.Node == node) is not { Endpoint: not null } row)
            return null;
        IPEndPoint backend = BackendOf(row);
        IReadOnlyDictionary<ulong, CharacterUnitRow> bodies = registry.CharacterUnits();
        ulong[] players =
        [
            .. _clients
                .Values.Where(x =>
                    x.BackendEndpoint.Equals(backend)
                    && bodies.TryGetValue(x.ClientId, out CharacterUnitRow? body)
                    && !body.Dead
                    && body.Character != 0
                )
                .Select(x => x.ClientId)
                .Order(),
        ];
        return players.Length == 0
            ? null
            : $"the session(s) of client(s) {string.Join(", ", players)}, whose bodies live";
    }

    private async Task<JsonElement> PostNode(NodeRegistration node, string route, string? body)
    {
        // The node holds a bind only when it has a state.
        bool arrival =
            route.StartsWith("character-arrive?", StringComparison.Ordinal)
            || route.StartsWith("character-bind?", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(body);
        using var ended = new CancellationTokenSource();
        async Task<JsonElement> Post()
        {
            using HttpResponseMessage response = await (arrival ? _viewHttp : _http).PostAsync(
                NodeUrl(node, route),
                new StringContent(body ?? string.Empty),
                ended.Token
            );
            return await AnswerOf(node, route, response, ended.Token);
        }
        Task<JsonElement> call = Post();
        if (!arrival)
            return await call;
        var watch = Stopwatch.StartNew();
        await Task.WhenAny(call, Task.Delay(_http.Timeout));
        // A node that is gone or silent gets no longer than for any other call: the move counts among MaxBodySends, and a
        // maintenance pause waits for it.
        while (!call.IsCompleted && watch.Elapsed < ArrivalTimeout && Heard())
            await Task.WhenAny(call, Task.Delay(250));
        if (!call.IsCompleted)
            ended.Cancel();
        try
        {
            return await call;
        }
        catch (OperationCanceledException late) when (ended.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"{node.Node} /cluster/{route.Split('?')[0]} didn't answer in {watch.ElapsedMilliseconds} ms",
                late
            );
        }
        bool Heard() =>
            _registry!
                .Nodes()
                .Any(x =>
                    x.Node == node.Node
                    && x.Epoch == node.Epoch
                    && x.State == NodeState.Active
                    && DateTimeOffset.UtcNow - x.Heard < _registry.LeaseTtl
                );
    }

    /// <summary>SE-3431: a node that still builds the ship a body stands on answers once the ship runs, after 20 s at most
    /// (GhostGrids.DeferUntilStarted), and then has the time of any other call. Given up before that, the player was forced
    /// to reconnect although all went well.</summary>
    internal static TimeSpan ArrivalTimeout => TimeSpan.FromSeconds(20) + NodeCallTimeout;

    private static string NodeUrl(NodeRegistration node, string route) =>
        node.ControlEndpoint!.TrimEnd('/') + "/cluster/" + route;

    private static async Task<JsonElement> AnswerOf(
        NodeRegistration node,
        string route,
        HttpResponseMessage response,
        CancellationToken ended
    )
    {
        string payload = await response.Content.ReadAsStringAsync(ended);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"{node.Node} /cluster/{route.Split('?')[0]} answered {(int)response.StatusCode}: {payload.Trim()}"
            );
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>
    /// The automatic loop's check of character units: a connected client whose session is on another node than the
    /// one its row names (its body), with no follow under way, is reconnected after the grace, and the join routes it
    /// to its body. It replaces the partition-era reconnect of sessions away from their body.
    /// </summary>
    private void ReconnectSessionsAwayFromCharacter(ServedNode[] served)
    {
        if (_registry == null)
            return;
        _registry.SweepLostCharacterRows();
        foreach (CharacterDuplicate duplicate in _registry.CharacterDuplicatesDue())
            _ = CloseDuplicate(duplicate);
        // SE-2943: no body moves while a maintenance pause holds; they stay due until it ends.
        if (_registry.MaintenanceId == null)
        {
            foreach (CharacterLoad load in _registry.CharacterLoadsDue())
                _ = LoadSavedBody(load);
            StartHops();
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (ClientSession session in _clients.Values)
        {
            if (session.Client == null || session.SwitchingBackend)
                continue;
            if (_characterFollows.ContainsKey(session.ClientId))
            {
                // A node that keeps refusing the hop does not hold back the reconnect. A refusal counts until the next
                // hop has had its time.
                if (
                    !_hopRefused.TryGetValue(session.ClientId, out DateTime refused)
                    || DateTime.UtcNow - refused > 2 * HopRetry
                )
                    _characterAwaySince.TryRemove(session.ClientId, out _);
                continue;
            }
            string? bodyNode = _registry.CharacterSessionNode(session.ClientId);
            string backend = session.BackendEndpoint.ToString();
            string? sessionNode = served
                .FirstOrDefault(node => node.Backend.ToString() == backend)
                ?.Node;
            if (bodyNode == null || sessionNode == null || bodyNode == sessionNode)
            {
                _characterAwaySince.TryRemove(session.ClientId, out _);
                continue;
            }
            DateTimeOffset since = _characterAwaySince.GetOrAdd(session.ClientId, now);
            if (now - since < SessionAwayGrace)
                continue;
            _characterAwaySince.TryRemove(session.ClientId, out _);
            ForceReconnect(
                session,
                $"session on {sessionNode} but its character unit is on {bodyNode} for {(now - since).TotalSeconds:F0}s"
            );
        }
    }

    /// <summary>Starts the hops that are due: each pass of the unit loop, and at once for a body held on the floor of
    /// another node's ship (SE-3189).</summary>
    private void StartHops()
    {
        if (_registry!.MaintenanceId != null)
            return;
        foreach (
            (ulong client, string source, string target, long unit) in _registry.CharacterHopsDue()
        )
        {
            if (
                _hopRefused.TryGetValue(client, out DateTime refused)
                && DateTime.UtcNow - refused < HopRetry
            )
                continue;
            // A hop is a follow without a flip: grant -1.
            var hop = new CharacterFollow(client, source, target, unit, -1, DateTime.UtcNow);
            if (_characterFollows.TryAdd(client, hop))
                _ = Task.Run(() => FollowBody(hop));
        }
    }

    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _characterAwaySince = new();

    /// <summary>When a source last refused the client's hop: the next one waits <see cref="HopRetry"/>.</summary>
    private readonly ConcurrentDictionary<ulong, DateTime> _hopRefused = new();
    private static readonly TimeSpan HopRetry = TimeSpan.FromSeconds(5);

    /// <summary>Has a node close its second living copy of a body, without saving it (GatewayRegistry.DuplicateIgnored).</summary>
    private async Task CloseDuplicate(CharacterDuplicate duplicate)
    {
        try
        {
            JsonElement closed = await PostNode(
                ControlNode(_registry!, duplicate.Close),
                $"character-close?client={duplicate.Client}&character={duplicate.Character}&kept={duplicate.Kept}",
                null
            );
            Console.WriteLine(
                $"Character of client {duplicate.Client}: close of the copy on {duplicate.Close}: {closed}"
            );
            _registry!.CharacterDuplicateClosed(duplicate.Client);
        }
        catch (Exception error)
        {
            Console.WriteLine(
                $"Character of client {duplicate.Client}: close of the copy on {duplicate.Close} failed: {error.Message}"
            );
        }
    }

    /// <summary>Brings a body alone whose node was lost back from its save (GatewayRegistry.LoadSavedBody).</summary>
    private async Task LoadSavedBody(CharacterLoad load)
    {
        await BeginBodyMove();
        try
        {
            JsonElement arrived = await PostNode(
                ControlNode(_registry!, load.Node),
                $"character-arrive?client={load.Client}&saved={load.At}",
                load.Body
            );
            Console.WriteLine(
                $"Character of client {load.Client} loaded from its save on {load.Node}: {arrived}"
            );
        }
        catch (Exception error)
        {
            Console.WriteLine(
                $"Character of client {load.Client} failed to load on {load.Node}: {error.Message}"
            );
            _registry!.CharacterLoadFailed(load.Client);
        }
        finally
        {
            EndBodyMove();
        }
    }
}
