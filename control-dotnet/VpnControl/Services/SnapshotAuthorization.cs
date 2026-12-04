using System.Security.Cryptography;
using System.Text.Json;
using VpnControl.Proto;

namespace VpnControl.Services;

// The shared lab admin token identifies the administrator role. The audit
// entry stays with its exact outbox snapshot, including after acknowledgement.
internal sealed record SnapshotAuthorization(
    string NodeId, string BackendInstanceId, long Revision, string Sha256,
    string AuthorizedBy, string Reason, DateTimeOffset AuthorizedAt)
{
    public const string PropertyName = "force_authorization";

    public static bool Matches(JsonElement payload, ControlCommand command, PeerSnapshot snapshot)
    {
        if (!payload.TryGetProperty(PropertyName, out var value) ||
            value.Deserialize<SnapshotAuthorization>() is not { } authorization ||
            authorization.NodeId != command.NodeId ||
            authorization.BackendInstanceId != command.BackendInstanceId ||
            authorization.AuthorizedBy != "lab-admin" || string.IsNullOrWhiteSpace(authorization.Reason) ||
            authorization.AuthorizedAt == default ||
            (ulong)authorization.Revision != command.Revision ||
            snapshot.Revision != command.Revision ||
            authorization.Sha256 != Convert.ToHexString(snapshot.Sha256Digest.Span))
        {
            return false;
        }

        return SHA256.HashData(snapshot.PeerList.Span).AsSpan().SequenceEqual(snapshot.Sha256Digest.Span);
    }
}
