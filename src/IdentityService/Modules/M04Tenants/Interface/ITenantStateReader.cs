namespace IdentityService.Modules.M04Tenants.Interface;

/// <summary>
/// IF-10.x (NEW-12, ADR-17 §2): leitura do estado completo do tenant, do banco, na transação corrente. O M-04 é o dono
/// de <c>tenant</c> e <c>tenant_scope</c> (ADR-10); usada pelo M-04 (EP-06), pelo M-12 (EP-08) e pela carga inicial.
/// Devolve <c>null</c> se o tenant não existe. A implementação entra na T-004.
/// </summary>
public interface ITenantStateReader
{
    Task<TenantStatePayload?> GetTenantStateAsync(Guid tenantId, CancellationToken cancellationToken = default);
}
