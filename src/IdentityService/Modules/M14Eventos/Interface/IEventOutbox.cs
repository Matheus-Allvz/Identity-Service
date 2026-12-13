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

    /// <summary>
    /// C12 (EV-07, ADR-24): tópico <c>usuario_atualizado</c>, chave <c>user_id</c>, <c>schema_version = 1</c>, sem dado
    /// pessoal (nem nome, nem e-mail). <paramref name="change"/> é <c>DELETED</c>, <c>RESTORED</c>, <c>ANONYMIZED</c> ou
    /// <c>PROFILE_UPDATED</c>; <paramref name="status"/> é o status derivado da conta (no <c>RESTORED</c>, o status
    /// restaurado, ADR-26). Só grava com <c>USUARIO_EVENT_ENABLED</c> ligado; desligado devolve <c>null</c> e não grava
    /// nada. Grava na transação corrente; quem chama faz o <c>SaveChanges</c>.
    /// </summary>
    Guid? EnqueueUserUpdated(Guid userId, string status, string change);
}
