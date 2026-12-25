# A dead player on a retiring node

[SE-2947](https://tasks.cometworks.se/tasks/SE-2947). This is the interval between a player's death or relog and respawn in CharacterUnits. The session stays connected and the target has the player's identity binding. Both nodes stay reachable. P2-RETIRE-BODYLESS exercises the client and the respawn screen.

| Action | Implementation |
| --- | --- |
| FinishDeath | FinishPendingDeath ends a pending death countdown on the source while the client is still attached. A relog starts past that countdown. |
| RespawnAtSource | A living character disqualifies the client from a bodyless move even if its Registry row still says dead. |
| Detach | CharacterUnits checks the player on the game thread and exports the replication view with no character. It answers after the network thread has sent the view's removals (WaitQueuedPacketsSent). |
| Switch | The Gateway switches the backend in MoveSessionToBody. The first scale-in pass over the retiring node, while it still drains, or a close starts it for each dead player's session with SwitchClientsOff, which runs SwitchBodyless off the unit control thread. A respawn in a unit that stays in the home region starts it too, for the one player who asked, and so does the preview of its medical room on the respawn screen (SendDeadPlayer, SE-3063). A unit loaded in the player's own region does the same when the session is in another one (StaysForPlayer, SE-3098), so a player who changes its mind moves twice (ChooseAgain). The preview goes along like the pending respawn (TakePreview, AddPreview). So does a room selected after the source let the client go and before the Gateway held its packets: the Gateway asks the source for it once the detach is acknowledged (LateRoom, 2 s at most), and it replaces the older one. The Gateway holds the node packets for the client from the detach on, so the source's last removals reach it at once: the respawn screen doesn't ask for a room whose grid the client still has. The model leaves the previews and the held packets out. |
| CloseSource | ScaleInPass closes the node in the first pass that finds no such switch running, CloseNode waits for them, both 30 s at most (BodylessSwitchPatience). |
| AdoptReady | The destination runs adopt-ready. ReplicationServerPatch.CreateBodylessPlayer uses the binding to restore the player. |
| Respawn | The client can respawn with its existing player. |
| ChooseAgain | The dead player selects a unit on another node instead: SendDeadPlayer starts the next move, off the last one's target. MovedJustNow holds it until the last move has ended, and so does the session's SwitchLock. |

The phase tracks the Gateway switch. The body is a living character, and the player is the node's player record. The source says whether the retiring node still answers. Only the drain is fair. The user can stay on the medical screen indefinitely.

The source of a respawn in a unit that stays home, or that is in the player's own region, need not retire. Those are the behaviors in which CloseSource never happens: it has no fairness, so the checks cover them. The pending respawn travels with the switch and the destination answers it, which is Respawn right after AdoptReady.

- S1 `OwnPlayer` requires a living body and its player to be on the same node.
- L1 `CanRespawn` requires, after each move, either a living character or a player on the destination who can request a respawn.

`Adopt = FALSE` reproduces the transport-only switch from [SE-2947](https://tasks.cometworks.se/tasks/SE-2947). It leaves no player at the destination and violates L1.

`HoldClose = FALSE` (`EarlyClose.cfg`) closes the source while the switch still needs its answer. The player has no node to respawn on, which violates L1.
