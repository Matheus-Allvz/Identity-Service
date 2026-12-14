using System.Text.Json;
using System.Text.Json.Serialization;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M00Transversal.Audit;

public class AuditLog : IAuditLog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IdentityDbContext _dbContext;
    private readonly IAuthContext _authContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AuditLog>? _logger;

    public AuditLog(
        IdentityDbContext dbContext,
        IAuthContext authContext,
        TimeProvider timeProvider,
        ILogger<AuditLog>? logger = null)
    {
        _logger = logger;
        _dbContext = dbContext;
        _authContext = authContext;
        _timeProvider = timeProvider;
    }

    public void Append(
        AuditEventType eventType,
        Guid? userId,
        Guid? actorUserId,
        Guid? tenantId,
        Guid? groupId,
        string? ticketId,
        object? metadata)
    {
        var finalActorUserId = _authContext.ActorUserId ?? actorUserId;
        var finalTicketId = _authContext.ActorUserId != null ? _authContext.TicketId : ticketId;

        var metadataJson = metadata != null
            ? JsonSerializer.Serialize(metadata, JsonOptions)
            : "{}";

        var logEntry = new AuthAuditLog
        {
            Id = Guid.CreateVersion7(_timeProvider.GetUtcNow()),
            EventType = eventType,
            UserId = userId,
            ActorUserId = finalActorUserId,
            TenantId = tenantId,
            GroupId = groupId,
            TicketId = finalTicketId,
            IpAddress = _authContext.IpAddress,
            CorrelationId = _authContext.CorrelationId,
            Metadata = metadataJson,
            CreatedAt = _timeProvider.GetUtcNow()
        };

        _dbContext.AuthAuditLogs.Add(logEntry);

        RecordMutation(eventType, userId, finalActorUserId, tenantId);
    }

    // T-049: toda mutação da gestão de usuários passa por aqui; uma métrica e uma linha de log por evento.
    // O log leva só identificadores e a operação: nunca e-mail, nome nem metadata (que pode ter dado pessoal).
    private void RecordMutation(AuditEventType eventType, Guid? userId, Guid? actorUserId, Guid? tenantId)
    {
        var (family, op) = MutationOp(eventType);
        if (family is null)
        {
            return;
        }

        if (family == "member")
        {
            IdentityTelemetry.MemberChange(op);
        }
        else if (family == "lifecycle")
        {
            IdentityTelemetry.UserLifecycle(op);
        }

        _logger?.LogInformation(
            "Mutação {Operation}: correlation_id {CorrelationId}, ator {ActorUserId}, alvo {TargetUserId}, tenant {TenantId}.",
            eventType, _authContext.CorrelationId, actorUserId, userId, tenantId);
    }

    /// <summary>Classifica o evento: "member" e "lifecycle" também viram métrica; "other" só gera o log; leituras e login ficam fora.</summary>
    internal static (string? Family, string Op) MutationOp(AuditEventType eventType) => eventType switch
    {
        AuditEventType.MEMBER_ADDED => ("member", "add"),
        AuditEventType.MEMBER_ROLES_CHANGED => ("member", "roles"),
        AuditEventType.MEMBER_UPDATED => ("member", "update"),
        AuditEventType.MEMBER_STATUS_CHANGED => ("member", "status"),
        AuditEventType.MEMBER_REMOVED => ("member", "remove"),
        AuditEventType.USER_DELETED => ("lifecycle", "delete"),
        AuditEventType.USER_RESTORED => ("lifecycle", "restore"),
        AuditEventType.USER_ANONYMIZED => ("lifecycle", "anonymize"),
        AuditEventType.ANONYMIZATION_REQUESTED => ("lifecycle", "anonymization_request"),
        AuditEventType.USER_UNLOCKED => ("lifecycle", "unlock"),
        AuditEventType.USER_CREATED => ("lifecycle", "create"),
        AuditEventType.INVITE_ACCEPTED => ("lifecycle", "invite_accept"),
        AuditEventType.USER_UPDATED or AuditEventType.EMAIL_CHANGE_REQUESTED or AuditEventType.SESSION_REVOKED
            or AuditEventType.MEMBER_SESSIONS_REVOKED or AuditEventType.INVITE_SENT or AuditEventType.USER_STATUS_CHANGED
            or AuditEventType.TEMP_PASSWORD_REISSUED or AuditEventType.PASSWORD_CHANGED => ("other", eventType.ToString()),
        _ => (null, "")
    };
}
