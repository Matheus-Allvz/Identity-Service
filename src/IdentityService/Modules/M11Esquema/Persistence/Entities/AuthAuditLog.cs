using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M11Esquema.Persistence.Entities;

public class AuthAuditLog
{
    public Guid Id { get; set; }
    public AuditEventType EventType { get; set; }
    public Guid? UserId { get; set; }
    public Guid? ActorUserId { get; set; }
    public Guid? ProjectId { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public Guid CorrelationId { get; set; }
    public string Metadata { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }

    public UserAccount? User { get; set; }
    public UserAccount? ActorUser { get; set; }
}
