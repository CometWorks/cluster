using System.Net;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    /// <summary>SE-2095: POST /admin/v1/roll starts (or resumes) a roll round, POST /admin/v1/roll/abort stops it.
    /// SE-2097: POST /admin/v1/roll/rollback rolls it back, POST /admin/v1/roll/confirm makes the candidate the
    /// deployment's revision.</summary>
    private void AdminRoll(HttpListenerContext context, AdminActor actor, string action)
    {
        Admin.RollRequest? start =
            action == "roll" ? ReadAdminBody<Admin.RollRequest>(context) : null;
        Admin.RollAbortRequest? stop = action is "roll-abort" or "roll-rollback"
            ? ReadAdminBody<Admin.RollAbortRequest>(context)
            : null;
        if (action == "roll" && string.IsNullOrWhiteSpace(start?.Candidate))
        {
            WriteAdminError(context, 400, "invalid_arguments", "A candidate revision is required.");
            return;
        }
        var record = BeginMutation(
            context,
            actor,
            action,
            start != null ? Fingerprint(start)
                : action == "roll-confirm" ? Fingerprint(new Admin.RollAbortRequest(""))
                : Fingerprint(stop ?? new Admin.RollAbortRequest("")),
            "roll",
            out bool replayed
        );
        if (record == null)
            return;
        if (!replayed)
        {
            try
            {
                Admin.RollStatus status = action switch
                {
                    "roll-abort" => _registry!.AbortRoll(
                        stop ?? new Admin.RollAbortRequest(""),
                        actor.Name
                    ),
                    "roll-rollback" => _registry!.RollBack(
                        stop ?? new Admin.RollAbortRequest(""),
                        actor.Name
                    ),
                    "roll-confirm" => _registry!.ConfirmRoll(actor.Name),
                    _ => _registry!.StartRoll(start!, actor.Name),
                };
                _registry.CompleteAdminOperation(
                    record.OperationId,
                    new Dictionary<string, string>
                    {
                        ["candidate"] = status.Candidate ?? "",
                        ["state"] = status.State?.ToString() ?? "",
                        ["back"] = status.Back.ToString(),
                    }
                );
            }
            catch (ArgumentException error)
            {
                _registry!.FailAdminOperation(
                    record.OperationId,
                    "invalid_arguments",
                    error.Message
                );
            }
            catch (RegistryConflictException error)
            {
                _registry!.FailAdminOperation(record.OperationId, "roll_conflict", error.Message);
            }
        }
        WriteOperation(context, record);
    }
}
