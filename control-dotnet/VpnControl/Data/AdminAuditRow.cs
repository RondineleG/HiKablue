namespace VpnControl.Data;

public sealed class AdminAuditRow
{
    public Guid Id { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public Guid CorrelationId { get; init; }
    public string? Issuer { get; init; }
    public string? Subject { get; init; }
    public string? Role { get; init; }
    public required string Operation { get; init; }
    public Guid? TargetId { get; init; }
    public required string Outcome { get; init; }
    public required string Reason { get; init; }
    public string? NodeId { get; init; }
    public string? BackendId { get; init; }
    public long? SnapshotRevision { get; init; }
    public string? SnapshotDigest { get; init; }
}
