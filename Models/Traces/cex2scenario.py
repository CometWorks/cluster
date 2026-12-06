#!/usr/bin/env python3
"""Turn a TLC counterexample of the Handover model into the skeleton of a rig scenario.

    cex2scenario.py TLC_LOG [SCENARIO_ID] > Test/scenarios_<name>.py

The skeleton lists the counterexample's steps in order. Steps the cluster takes by itself become
waits, failures become the fault injections the rig already has (kill a node, stop and continue a
node process to make a request late, kill the Gateway, pause a handover after its capture), and the
violated property becomes the final check. It is a starting point: the waits name what to wait
for, and whoever finishes the scenario writes the polling against the scenario's own helpers.
"""

import re
import sys
from pathlib import Path

SOURCE_CALLS = {"capture", "thaw", "release"}
SENT_BY = {"capture": "GwBegin", "prepare": "GwCaptured", "import": "GwPrepared"}
HANDLERS = {
    "OnCapture": "capture",
    "OnPrepare": "prepare",
    "OnImport": "import",
    "OnCommit": "commit",
    "OnDiscard": "discard",
    "OnThaw": "thaw",
    "OnRelease": "release",
}

# What the Gateway does by itself: the scenario only waits for the log line.
WAITS = {
    "GwCaptured": "Gateway log: state=captured",
    "GwPrepared": "Gateway log: state=prepared",
    "GwImported": "Gateway log: state=imported, then the Registry activates the record",
    "GwCommit": "Gateway log: state=committed (the commit point)",
    "GwTargetCommitted": "Gateway log: state=target-committed",
    "GwReleased": "Gateway log: state=released",
    "GwDiscardAcked": "Gateway log: state=discarded",
    "GwThawAcked": "Gateway log: state=source-thawed, and state=aborted if the Registry aborts",
    "RcDone": "Gateway log: state=restart-<action> for the transfer",
    "Reconcile": "the next reconciliation pass probes both nodes",
    "RcSend": "reconciliation sends its next cleanup call",
    "RcAck": "that call is answered",
    "Expire": "Gateway log: lease expired partition=<p> node=<node>",
    "LeaseLapse": "the node's lease TTL passes without a heartbeat",
    "Recover": "node log: recovery claimed partition <p>",
    "FencedPurge": "node log: the fenced-orphan purge closes the partition",
}

PROPERTIES = {
    "OneSimulating": "no moment at which two nodes report the partition as simulated",
    "CommitNeedsRegistry": "the target did not go live without a committed record",
    "NoThawAndCommit": "the transfer is not both committed and thawed",
    "RegistryKnowsLive": "every node simulating the partition is its Registry owner",
    "NoCopyAfterThaw": "the target holds no imported copy after the source thawed",
    "Unfreezes": "the source's copy does not stay frozen",
    "Settles": "the handover record is aborted or finalized",
    "StagedResolves": "the target's staged copy is committed or discarded",
}


def states_of(text):
    """[(action, {variable: value})] of the counterexample."""
    text = text.split("\nError:", 1)[-1]
    found = []
    for state in re.split(r"\n(?=State \d+:)", text)[1:]:
        head, _, body = state.partition("\n")
        action = re.search(r"<(\w+)", head)
        values = {
            m.group(1): " ".join(m.group(2).split())
            for m in re.finditer(r"/\\ (\w+) = (.*?)(?=\n/\\ |\Z)", body.split("\n\n")[0], re.S)
        }
        if action or not found:  # the first state, then one per step; not "Stuttering"
            found.append((action.group(1) if action else "Init", values))
    return found


def changed_node(before, after, variable):
    old = dict(re.findall(r"(\w+) (?:\|->|:>) (\w+)", before.get(variable, "")))
    new = dict(re.findall(r"(\w+) (?:\|->|:>) (\w+)", after.get(variable, "")))
    return next((n for n in new if old.get(n) != new[n]), None)


def lease_node(before, after):
    def rows(values):
        return dict(
            re.findall(
                r"(\w+) \|-> \[(epoch \|-> \d+, state \|-> \"\w+\", lease \|-> \w+)\]",
                values.get("reg", ""),
            )
        )

    old, new = rows(before), rows(after)
    return next((n for n in new if old.get(n) != new[n]), None)


def slot(node):
    return "node-" + node[1:] if node and re.fullmatch(r"n\d+", node) else f"<{node}>"


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    text = Path(sys.argv[1]).read_text()
    name = sys.argv[2] if len(sys.argv) > 2 else "P3-MODEL-TRACE"
    violated = re.search(r"Invariant (\w+) is violated|property (\w+) is violated", text)
    violated = next((g for g in (violated.groups() if violated else ()) if g), None)
    states = states_of(text)
    if len(states) < 2:
        sys.exit("no counterexample in this log")

    steps, src, dst = [], "n1", "n2"
    late = {}  # call the Gateway gave up on -> the node held (stopped) so that it stays unanswered
    stopped = set()

    def hold(call, node, before_action):
        """Stops the node before the call is sent; its handler step becomes the continue."""
        late[call] = node
        if node in stopped:
            return
        stopped.add(node)
        at = next((i for i, s in enumerate(steps) if s[1] == before_action), len(steps))
        steps.insert(
            at,
            [
                "call",
                "hold",
                f"stop_process(bench, {slot(node)!r})  # SIGSTOP",
                f"so the {call} request is still unanswered when the Gateway gives up",
            ],
        )
        handled = next((s for s in steps if s[1] == "On" + call.capitalize()), None)
        if handled:  # the model lost the answer; on the rig the request is handled late instead
            steps.remove(handled)

    def resume(call, node, into):
        if node in stopped:
            stopped.discard(node)
            into.append(
                [
                    "call",
                    "On" + call.capitalize(),
                    f"continue_process(bench, {slot(node)!r})  # SIGCONT",
                    f"the late {call} request is handled on {slot(node)} now",
                ]
            )

    for (_, before), (action, after) in zip(states, states[1:]):
        if action == "GwBegin":
            record = re.search(r"src \|-> (\w+).*?dst \|-> (\w+)", after.get("reg", ""))
            src, dst = record.groups() if record else (src, dst)
            steps.append(
                [
                    "call",
                    action,
                    f"handover = start_handover(bench, PARTITION, "
                    f"source={slot(src)!r}, target={slot(dst)!r})",
                    "the Gateway records the handover and asks the source to capture",
                ]
            )
        elif action in HANDLERS:
            call = HANDLERS[action]
            node = src if call in SOURCE_CALLS else dst
            if call in late and node in stopped:
                resume(call, node, steps)
            elif node in stopped:
                steps.append(
                    [
                        "note",
                        action,
                        f"{slot(node)} is stopped: the {call} request waits " "until it continues",
                        "",
                    ]
                )
            else:
                steps.append(["wait", action, f"{slot(node)} log: handover_phase phase={call}", ""])
        elif action in ("GwFail", "GwDiscardFailed", "GwThawFailed"):
            phase = re.search(r'phase \|-> "(\w+)"', before.get("gw", "")).group(1)
            call = {"CleanDiscard": "discard", "CleanThaw": "thaw"}.get(phase, phase.lower())
            if call in SOURCE_CALLS | {"prepare", "import", "discard"}:
                hold(call, src if call in SOURCE_CALLS else dst, SENT_BY.get(call, action))
            steps.append(
                [
                    "wait",
                    action,
                    f"the Gateway's {call} call times out",
                    (
                        "it gives up; the request stays in flight"
                        if call != "commit"
                        else "the Registry refuses the commit"
                    ),
                ]
            )
        elif action in ("GwGiveUpCommitted", "RcFailHard", "RcFailSpurious", "RcLossy"):
            steps.append(["wait", action, "the Gateway's pending call times out or is refused", ""])
        elif action == "NodeCrash":
            node = changed_node(before, after, "alive")
            stopped.discard(node)
            steps.append(["call", action, f"bench.cluster.kill(slot={slot(node)!r})", "SIGKILL"])
        elif action == "NodeRestart":
            node = changed_node(before, after, "alive")
            steps.append(
                [
                    "call",
                    action,
                    f"bench.cluster.start(slot={slot(node)!r})",
                    "the node registers under a new epoch",
                ]
            )
        elif action == "GatewayCrash":
            for call, sender in SENT_BY.items():  # sent, not handled yet: late from here on
                if any(x[1] == sender for x in steps) and not any(
                    x[1] == "On" + call.capitalize() for x in steps
                ):
                    hold(call, src if call in SOURCE_CALLS else dst, sender)
            steps.append(
                [
                    "call",
                    action,
                    "restart_gateway(bench)  # SIGKILL, then start",
                    "grants and the running flow are gone, the Registry keeps its state",
                ]
            )
        elif action in ("LeaseLapse", "Expire"):
            steps.append(
                [
                    "wait",
                    action,
                    WAITS[action].replace("<node>", slot(lease_node(before, after))),
                    "",
                ]
            )
        elif action in ("Recover", "FencedPurge"):
            node = changed_node(before, after, "live")
            steps.append(["wait", action, f"{slot(node)}: " + WAITS[action], ""])
        else:
            steps.append(
                ["wait", action, WAITS.get(action, "(no log line known for this step)"), ""]
            )
    for call, node in late.items():  # whatever is still held is handled after the last step
        resume(call, node, steps)

    out = [
        f'"""{name}: replay of a TLC counterexample of Models/Handover.',
        "",
        f"Generated by Models/Traces/cex2scenario.py from {Path(sys.argv[1]).name}"
        + (f"; the model's property {violated} fails at the end." if violated else "."),
        "The helpers named here (start_handover, stop_process, continue_process, restart_gateway,",
        "wait_for) are to be bound to the rig's own: scenarios_saves.PausedHandover and",
        "_handover_url, os.kill(pid, SIGSTOP / SIGCONT) as in scenarios_recovery, the Gateway",
        "kill and restart of scenarios_recovery, and a poll of the Gateway and node logs.",
        '"""',
        "",
        "PARTITION = 3  # the partition the scenario places its test grid in",
        "",
        "",
        f"def {name.lower().replace('-', '_')}(bench) -> list:",
        "    checks = []",
    ]
    for number, (kind, action, line, note) in enumerate(steps, 1):
        out.append(f"    # {number}. {action}" + (f": {note}" if note else ""))
        out.append(
            f"    {line}"
            if kind == "call"
            else f"    # {line}" if kind == "note" else f"    wait_for(bench, {line!r})"
        )
    out.append("    # The model's violated property, as the scenario's verdict:")
    verdict = PROPERTIES.get(
        violated,
        "the liveness property of the configuration: what was "
        "frozen or staged at the last step is settled",
    )
    out.append(f"    checks.append(check(bench, {verdict!r}))")
    out.append("    return checks")
    print("\n".join(out))


if __name__ == "__main__":
    main()
