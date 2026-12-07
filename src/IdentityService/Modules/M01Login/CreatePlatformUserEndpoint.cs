using System.Text.Json;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-20 (NEW-10): POST /api/v1/platform/users. Um PLATFORM_ADMIN sem impersonation cria uma conta da equipe da
/// plataforma (PLATFORM_ADMIN ou SUPPORT_AGENT), sem vínculo a tenant, com senha temporária e troca obrigatória.
/// Nenhum evento (o EV-05 é de cadastro em tenant). A senha só existe na resposta 201.
/// </summary>
public static class CreatePlatformUserEndpoint
{
    private const string CredentialModeTemporaryPassword = "TEMPORARY_PASSWORD";

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "email", "name", "platform_role" };

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        IUserAccountProvisioner provisioner,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // JSON estrito, tipos, name, platform_role e e-mail (nesta ordem, como no EP-15).
        var root = await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, AllowedKeys);

        var rawEmail = ReadString(root, "email");
        var rawName = ReadString(root, "name");
        var rawRole = ReadString(root, "platform_role");

        var name = rawName.Trim();
        if (name.Length is < 2 or > 160)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // Só PLATFORM_ADMIN ou SUPPORT_AGENT; NONE, ausente ou desconhecido é 400.
        var platformRole = rawRole switch
        {
            "PLATFORM_ADMIN" => PlatformRole.PLATFORM_ADMIN,
            "SUPPORT_AGENT" => PlatformRole.SUPPORT_AGENT,
            _ => throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado")
        };

        // Mesma regra de formato do login e do EP-15 (PRS-11): inválido é 422 ERR-VAL-003 (catálogo).
        var email = CredentialFormat.ValidateEmail(rawEmail).ToLowerInvariant();

        // Autorização: token com act é negado primeiro; depois só PLATFORM_ADMIN.
        if (authContext.ActorUserId.HasValue || authContext.PlatformRole != PlatformRole.PLATFORM_ADMIN)
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        // E-mail já existente: 409, e a conta existente não muda (nunca é promovida).
        if (await dbContext.UserAccounts.AsNoTracking().AnyAsync(u => u.Email == email, cancellationToken))
        {
            throw new ApiErrorException("ERR-CTX-005", "Conflito de unicidade de registo");
        }

        var callerId = authContext.UserId!.Value;
        var now = timeProvider.GetUtcNow();

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var created = provisioner.CreateUserAccount(email, name, CredentialModeTemporaryPassword, platformRole);

        // Auditoria sem e-mail, nome nem senha.
        auditLog.Append(AuditEventType.USER_CREATED, created.UserId, callerId, null, null, null, new { platform_role = rawRole });

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Outro pedido cadastrou o mesmo e-mail entre a verificação e a gravação.
            throw new ApiErrorException("ERR-CTX-005", "Conflito de unicidade de registo");
        }

        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        var responsePayload = new
        {
            user_id = created.UserId.ToString("D"),
            email,
            name,
            platform_role = rawRole,
            must_change_password = true,
            temporary_password = created.TemporaryPassword,
            temporary_password_expires_at = created.TemporaryPasswordExpiresAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };

        return Results.Created($"/api/v1/platform/users/{created.UserId:D}", responsePayload);
    }

    private static string ReadString(JsonElement root, string name)
    {
        var prop = root.GetProperty(name);
        if (prop.ValueKind != JsonValueKind.String)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return prop.GetString()!;
    }
}
