using IdentityService.Modules.M04Tenants.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M13Isolamento.Interface;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M04Tenants;

/// <summary>
/// IF-10.x (NEW-12, ADR-17 §2): lê o estado completo do tenant DIRETO DO BANCO, na transação corrente. O M-04 é o dono de
/// <c>tenant</c> e <c>tenant_scope</c> (ADR-10). Usa só leituras sem rastreamento e projeções, então o resultado nunca vem
/// de uma entidade em memória: <c>UpdatedAt</c> é o valor gravado (com a precisão do banco), e a lista de escopos é a
/// completa, com <c>TENANT_ADMIN</c> e os inativos. <c>tenant_scope</c> tem RLS: a leitura roda com a liberação local do
/// fluxo de autenticação (<c>app.auth_flow</c>, via <see cref="ITenantIsolation"/>), restrita ao id pedido.
/// </summary>
public class TenantStateReader : ITenantStateReader
{
    private readonly IdentityDbContext _dbContext;
    private readonly ITenantIsolation _tenantIsolation;

    public TenantStateReader(IdentityDbContext dbContext, ITenantIsolation tenantIsolation)
    {
        _dbContext = dbContext;
        _tenantIsolation = tenantIsolation;
    }

    public Task<TenantStatePayload?> GetTenantStateAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        _tenantIsolation.ExecuteWithBypassAsync(_dbContext, async db =>
        {
            var tenant = await db.Tenants
                .AsNoTracking()
                .Where(t => t.Id == tenantId)
                .Select(t => new
                {
                    t.Id,
                    t.GroupId,
                    t.Cnpj,
                    t.LegalName,
                    t.BranchType,
                    t.GeoLat,
                    t.GeoLng,
                    t.Status,
                    t.UpdatedAt
                })
                .SingleOrDefaultAsync(cancellationToken);

            if (tenant is null)
            {
                return (TenantStatePayload?)null;
            }

            var scopes = await db.TenantScopes
                .AsNoTracking()
                .Where(s => s.TenantId == tenantId)
                .OrderBy(s => s.Scope)
                .Select(s => new TenantStateScope(s.Scope, s.IsActive))
                .ToListAsync(cancellationToken);

            return new TenantStatePayload(
                tenant.Id,
                tenant.GroupId,
                tenant.Cnpj,
                tenant.LegalName,
                tenant.BranchType,
                tenant.GeoLat,
                tenant.GeoLng,
                tenant.Status,
                scopes,
                tenant.UpdatedAt);
        });
}
