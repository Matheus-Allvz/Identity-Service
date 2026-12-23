using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-54 (AC-005.2): <c>POST /api/v1/users</c>, só para PLATFORM_ADMIN. A conta nasce sem senha
/// utilizável e com troca pendente. Com o envio de e-mail ligado, segue o convite (<c>invite_sent: true</c>); desligado,
/// o administrador usa a senha temporária. Criar outro administrador pede a senha de quem cria (ADR-27 §2.4).
/// </summary>
public static class CreateUserEndpoint
{
    public const string Path = "/api/v1/users";
    private const string CredentialModeTemporaryPassword = "TEMPORARY_PASSWORD";

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "email", "name", "platform_role", "current_password" };
    private static readonly string[] RequiredKeys = ["email", "name", "platform_role"];

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "user_creation";

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        IUserAccountProvisioner provisioner,
        OwnerPassword ownerPassword,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // JSON estrito, tipos, name, platform_role e e-mail.
        var root = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, RequiredKeys);

        var rawEmail = StrictJson.ReadString(root, "email");
        var name = StrictJson.ReadName(root);
        var rawRole = StrictJson.ReadString(root, "platform_role");

        if (rawRole is not (nameof(PlatformRole.NONE) or nameof(PlatformRole.PLATFORM_ADMIN))
            || root.TryGetProperty("current_password", out _) != (rawRole == nameof(PlatformRole.PLATFORM_ADMIN)))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // Mesma regra de formato do login (PRS-11): inválido é 422 ERR-VAL-003.
        var email = CredentialFormat.ValidateEmail(rawEmail).ToLowerInvariant();

        // Só com a sessão aberta ninguém cria administrador, e a recusa vem antes de dizer se o e-mail existe.
        var attempt = rawRole == nameof(PlatformRole.PLATFORM_ADMIN)
            ? await ownerPassword.VerifyAsync(StrictJson.ReadString(root, "current_password"), Place, cancellationToken)
            : null;

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        if (attempt != null)
        {
            await ownerPassword.ConfirmAsync(attempt, cancellationToken);
        }

        // E-mail já existente: 409, e a conta existente não muda (nunca é promovida).
        if (await dbContext.UserAccounts.AsNoTracking().AnyAsync(u => u.Email == email, cancellationToken))
        {
            throw new ApiErrorException("ERR-CTX-005", "Conflito de unicidade de registo");
        }

        var services = httpContext.RequestServices;
        var mail = services.GetService<ITransactionalMail>();
        var inviteSent = mail is { SendingEnabled: true };
        var callerId = authContext.UserId!.Value;

        // A senha gerada é descartada (ninguém a recebe): a conta fica sem senha utilizável.
        var created = provisioner.CreateUserAccount(
            email, name, CredentialModeTemporaryPassword, Enum.Parse<PlatformRole>(rawRole));
        var account = dbContext.UserAccounts.Local.Single(u => u.Id == created.UserId);

        // Auditoria sem e-mail, nome nem senha.
        auditLog.Append(AuditEventType.USER_CREATED, created.UserId, callerId, null, new { platform_role = rawRole });

        var inviteTtl = services.GetRequiredService<UserCodeTtls>().Invite;
        if (inviteSent)
        {
            account.TemporaryPasswordExpiresAt = timeProvider.GetUtcNow().Add(inviteTtl);
            auditLog.Append(AuditEventType.INVITE_SENT, created.UserId, callerId, null, new { resend = false });
        }

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Outro pedido cadastrou o mesmo e-mail entre a verificação e a gravação.
            throw new ApiErrorException("ERR-CTX-005", "Conflito de unicidade de registo");
        }

        if (inviteSent)
        {
            await AccountInvite.SendAsync(services, mail!, created.UserId, email, account.PasswordHash, inviteTtl);
        }

        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        return Results.Created($"{Path}/{created.UserId:D}", new
        {
            id = created.UserId.ToString("D"),
            invite_sent = inviteSent
        });
    }
}
