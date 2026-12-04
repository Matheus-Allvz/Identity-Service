namespace IdentityService.Modules.M14Eventos.Interface;

public interface IEventOutbox
{
    Guid EnqueueTenantCreated(TenantCreatedPayload payload);
    /// <summary>IF-07.6 (EV-05): tópico usuario_cadastrado. Payload sem e-mail, nome, senha nem papéis.</summary>
    Guid EnqueueUserCreated(Guid userId, Guid tenantId, Guid groupId, Guid createdByUserId, DateTimeOffset createdAt);
    Guid EnqueueTenantBlocked(TenantBlockedPayload payload);
    Guid EnqueueUserLocked(Guid userId, DateTimeOffset lockedUntil, DateTimeOffset blockedAt);
    Guid EnqueueUserSuspended(Guid userId, string reason, DateTimeOffset blockedAt);
    Guid EnqueueSessionCompromised(SessionCompromisedPayload payload, FamilyContext family);
}
