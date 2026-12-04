using System.Data;
using System.Net.Mail;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-15: POST /api/v1/tenants/{tenant_id}/users. Cadastra a pessoa e a vincula ao tenant na mesma transação (NEW-08).</summary>
public static class CreateUserEndpoint
{
    private const string CredentialModeTemporaryPassword = "TEMPORARY_PASSWORD";

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "email",
        "name",
        "credential_mode",
        "role_ids",
        "is_owner",
        "can_view_group"
    };

    public static async Task<IResult> HandleAsync(
        string tenant_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        IUserAccountProvisioner provisioner,
        IEventOutbox eventOutbox,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // Passos 5 a 7: JSON, chaves, tipos, tenant_id do path, name, credential_mode, role_ids, e-mail.
        if (!Guid.TryParseExact(tenant_id, "D", out var tenantId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var root = await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, AllowedKeys);

        var rawEmail = ReadString(root, "email");
        var rawName = ReadString(root, "name");
        var credentialMode = ReadString(root, "credential_mode");
        var isOwner = MemberLinkValidation.ReadBoolean(root, "is_owner");
        var canViewGroup = MemberLinkValidation.ReadBoolean(root, "can_view_group");

        var name = rawName.Trim();
        if (name.Length is < 2 or > 160)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        if (!string.Equals(credentialMode, CredentialModeTemporaryPassword, StringComparison.Ordinal))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var roleIds = MemberLinkValidation.ReadRoleIds(root);
        var email = NormalizeEmail(rawEmail);

        // Passo 8: autorização (C15). Token com act é negado primeiro.
        if (authContext.ActorUserId.HasValue)
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        var isPlatformAdmin = authContext.PlatformRole == PlatformRole.PLATFORM_ADMIN;
        var isTenantAdmin = authContext.ViewMode != ViewMode.NONE &&
                            authContext.ActiveScope == OperationalScope.TENANT_ADMIN &&
                            authContext.Permissions.Contains("usuario:criar") &&
                            authContext.AllowedTenants.Contains(tenantId);

        if (!isPlatformAdmin && !isTenantAdmin)
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        // PRS-51: AuthorizeTenantWrite antes da primeira consulta ao banco.
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State == ConnectionState.Open)
        {
            await dbContext.Database.CloseConnectionAsync();
        }

        authContext.AuthorizeTenantWrite(tenantId);

        // Passo 9: existência (tenant, papéis).
        var tenant = await dbContext.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, cancellationToken);

        if (tenant == null)
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        var roles = await MemberLinkValidation.LoadRolesAsync(dbContext, roleIds, cancellationToken);

        // Passo 10: unicidade do e-mail normalizado.
        var emailTaken = await dbContext.UserAccounts
            .AsNoTracking()
            .AnyAsync(u => u.Email == email, cancellationToken);

        if (emailTaken)
        {
            throw new ApiErrorException("ERR-CTX-005", "Conflito de unicidade de registo");
        }

        // Passo 11: escopos ativos (RN-74).
        await MemberLinkValidation.EnsureRoleScopesActiveAsync(dbContext, tenantId, roles, cancellationToken);

        // Passo 12: transação única. Qualquer falha desfaz tudo.
        var now = timeProvider.GetUtcNow();
        var memberId = Guid.CreateVersion7(now);
        var callerId = authContext.UserId!.Value;

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var created = provisioner.CreateUserAccount(email, name, credentialMode);

        dbContext.TenantMembers.Add(new TenantMember
        {
            Id = memberId,
            TenantId = tenantId,
            UserId = created.UserId,
            IsOwner = isOwner,
            CanViewGroup = canViewGroup,
            Status = EntityStatus.ACTIVE,
            CreatedAt = now,
            UpdatedAt = now
        });

        foreach (var roleId in roleIds)
        {
            dbContext.MemberRoles.Add(new MemberRole
            {
                Id = Guid.CreateVersion7(now),
                TenantId = tenantId,
                TenantMemberId = memberId,
                RoleId = roleId,
                CreatedAt = now
            });
        }

        // Auditoria sem e-mail, nome nem senha.
        auditLog.Append(AuditEventType.USER_CREATED, created.UserId, callerId, tenantId, tenant.GroupId, null, new { });
        auditLog.Append(AuditEventType.MEMBER_ADDED, created.UserId, callerId, tenantId, tenant.GroupId, null, new { });

        eventOutbox.EnqueueUserCreated(created.UserId, tenantId, tenant.GroupId, callerId, now);

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        var sortedRoles = roles
            .Select(r => r.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        var responsePayload = new
        {
            user_id = created.UserId.ToString("D"),
            email,
            name,
            status = "ACTIVE",
            platform_role = "NONE",
            must_change_password = true,
            temporary_password = created.TemporaryPassword,
            temporary_password_expires_at = created.TemporaryPasswordExpiresAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            member_id = memberId.ToString("D"),
            tenant_id = tenantId.ToString("D"),
            is_owner = isOwner,
            can_view_group = canViewGroup,
            roles = sortedRoles,
            created_at = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };

        return Results.Created($"/api/v1/tenants/{tenantId:D}/members/{memberId:D}", responsePayload);
    }

    private static string ReadString(System.Text.Json.JsonElement root, string name)
    {
        var prop = root.GetProperty(name);
        if (prop.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return prop.GetString()!;
    }

    // Mesma regra de formato do login (RN-NEW08.3, PRS-11): trim, 5 a 320, endereço válido e igual ao interpretado, minúsculas.
    private static string NormalizeEmail(string rawEmail)
    {
        var trimmed = rawEmail.Trim();
        if (trimmed.Length is < 5 or > 320 ||
            !MailAddress.TryCreate(trimmed, out var parsed) ||
            parsed.Address != trimmed)
        {
            throw new ApiErrorException("ERR-VAL-003", "Formato de e-mail ou política de palavra-passe violada");
        }

        return trimmed.ToLowerInvariant();
    }
}
