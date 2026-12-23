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
        Guid? projectId,
        object? metadata)
    {
        var metadataJson = metadata != null
            ? JsonSerializer.Serialize(metadata, JsonOptions)
            : "{}";

        var logEntry = new AuthAuditLog
        {
            Id = Guid.CreateVersion7(_timeProvider.GetUtcNow()),
            EventType = eventType,
            UserId = userId,
            ActorUserId = actorUserId,
            ProjectId = projectId,
            IpAddress = _authContext.IpAddress,
            CorrelationId = _authContext.CorrelationId,
            Metadata = metadataJson,
            CreatedAt = _timeProvider.GetUtcNow()
        };

        _dbContext.AuthAuditLogs.Add(logEntry);

        RecordMutation(eventType, userId, actorUserId, projectId);
    }

    // T-049: toda mutação da gestão de usuários passa por aqui; uma métrica e uma linha de log por evento.
    // O log leva só identificadores e a operação: nunca e-mail, nome nem metadata (que pode ter dado pessoal).
    private void RecordMutation(AuditEventType eventType, Guid? userId, Guid? actorUserId, Guid? projectId)
    {
        var (family, op) = MutationOp(eventType);
        if (family is null)
        {
            return;
        }

        if (family == "lifecycle")
        {
            IdentityTelemetry.UserLifecycle(op);
        }

        _logger?.LogInformation(
            "Mutação {Operation}: correlation_id {CorrelationId}, ator {ActorUserId}, alvo {TargetUserId}, projeto {ProjectId}.",
            eventType, _authContext.CorrelationId, actorUserId, userId, projectId);
    }

    /// <summary>Classifica o evento: "lifecycle" também vira métrica; "other" só gera o log; leituras e login ficam fora.</summary>
    internal static (string? Family, string Op) MutationOp(AuditEventType eventType) => eventType switch
    {
        AuditEventType.USER_DELETED => ("lifecycle", "delete"),
        AuditEventType.USER_RESTORED => ("lifecycle", "restore"),
        AuditEventType.USER_ANONYMIZED => ("lifecycle", "anonymize"),
        AuditEventType.ANONYMIZATION_REQUESTED => ("lifecycle", "anonymization_request"),
        AuditEventType.USER_UNLOCKED => ("lifecycle", "unlock"),
        AuditEventType.USER_CREATED => ("lifecycle", "create"),
        AuditEventType.INVITE_ACCEPTED => ("lifecycle", "invite_accept"),
        AuditEventType.USER_UPDATED or AuditEventType.EMAIL_CHANGE_REQUESTED or AuditEventType.SESSION_REVOKED
            or AuditEventType.INVITE_SENT or AuditEventType.USER_STATUS_CHANGED
            or AuditEventType.TEMP_PASSWORD_REISSUED or AuditEventType.PASSWORD_CHANGED
            or AuditEventType.PROJECT_CREATED or AuditEventType.PROJECT_UPDATED
            or AuditEventType.PROJECT_STATUS_CHANGED or AuditEventType.PROJECT_ACCESS_GRANTED
            or AuditEventType.PROJECT_ACCESS_ROLE_CHANGED or AuditEventType.PROJECT_ACCESS_REMOVED
            or AuditEventType.MFA_ENABLED or AuditEventType.MFA_DEVICE_CHANGED or AuditEventType.MFA_DISABLED
            or AuditEventType.MFA_RECOVERY_CODES_GENERATED => ("other", eventType.ToString()),
        _ => (null, "")
    };
}
