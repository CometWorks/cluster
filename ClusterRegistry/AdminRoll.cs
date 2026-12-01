using System.Net;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    /// <summary>SE-2095: POST /admin/v1/roll starts (or resumes) a roll round, POST /admin/v1/roll/abort stops it.</summary>
    private void AdminRoll(HttpListenerContext context, AdminActor actor, bool abort)
    {
        Admin.RollRequest? start = abort ? null : ReadAdminBody<Admin.RollRequest>(context);
        Admin.RollAbortRequest? stop = abort
            ? ReadAdminBody<Admin.RollAbortRequest>(context)
            : null;
        if (!abort && string.IsNullOrWhiteSpace(start?.Candidate))
        {
            WriteAdminError(context, 400, "invalid_arguments", "A candidate revision is required.");
            return;
        }
        var record = BeginMutation(
            context,
            actor,
            abort ? "roll-abort" : "roll",
            abort ? Fingerprint(stop ?? new Admin.RollAbortRequest("")) : Fingerprint(start!),
            "roll",
            out bool replayed
        );
        if (record == null)
            return;
        if (!replayed)
        {
            try
            {
                Admin.RollStatus status = abort
                    ? _registry!.AbortRoll(stop ?? new Admin.RollAbortRequest(""), actor.Name)
                    : _registry!.StartRoll(start!, actor.Name);
                _registry.CompleteAdminOperation(
                    record.OperationId,
                    new Dictionary<string, string>
                    {
                        ["candidate"] = status.Candidate ?? "",
                        ["state"] = status.State?.ToString() ?? "",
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
