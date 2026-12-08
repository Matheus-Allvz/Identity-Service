using IdentityService.Modules.M04Tenants.Interface;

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

    /// <summary>
    /// IF-07.7 do ADR-17 (NEW-12, EV-06): tópico <c>empresa_atualizada</c>, chave <c>tenant_id</c>, estado completo
    /// lido do banco (IF-10.x), com <c>schema_version = 1</c>. Só é chamado com <c>EMPRESA_EVENT_ENABLED</c> ligado.
    /// Grava na transação corrente; quem chama faz o <c>SaveChanges</c>.
    /// </summary>
    Guid EnqueueTenantState(TenantStatePayload payload);
}
