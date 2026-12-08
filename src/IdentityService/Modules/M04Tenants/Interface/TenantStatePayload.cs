using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M04Tenants.Interface;

/// <summary>Um escopo do tenant no EV-06, inclusive <c>TENANT_ADMIN</c> e os inativos (ADR-17 §2).</summary>
public sealed record TenantStateScope(OperationalScope Scope, bool IsActive);

/// <summary>
/// NEW-12 (ADR-17 §2): estado completo do tenant para o EV-06 <c>empresa_atualizada</c>. Sempre lido do banco depois
/// do <c>SaveChanges</c> da mudança (IF-10.x), nunca montado da entidade em memória: <see cref="UpdatedAt"/> é a versão
/// do estado com a precisão gravada no banco (microssegundos). <c>schema_version</c> e <c>occurred_at</c> são postos na
/// gravação (IF-07.7). <see cref="LegalName"/> vai completa, sem corte. Sem dado de usuário, senha ou token.
/// Contrato das duas trilhas: não muda sem aviso.
/// </summary>
public sealed record TenantStatePayload(
    Guid TenantId,
    Guid GroupId,
    string Cnpj,
    string LegalName,
    BranchType BranchType,
    decimal GeoLat,
    decimal GeoLng,
    EntityStatus Status,
    IReadOnlyList<TenantStateScope> Scopes,
    DateTimeOffset UpdatedAt
);
