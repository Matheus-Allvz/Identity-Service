using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>IF-02.2 e IF-02.3. Escreve no contexto/transação do chamador; a senha nunca vai para log, auditoria nem span.</summary>
public class UserAccountProvisioner : IUserAccountProvisioner
{
    private const string CredentialModeTemporaryPassword = "TEMPORARY_PASSWORD";

    private readonly IdentityDbContext _dbContext;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ITemporaryPasswordGenerator _generator;
    private readonly TemporaryPasswordTtl _ttl;
    private readonly TimeProvider _timeProvider;

    public UserAccountProvisioner(
        IdentityDbContext dbContext,
        IPasswordHasher passwordHasher,
        ITemporaryPasswordGenerator generator,
        TemporaryPasswordTtl ttl,
        TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _passwordHasher = passwordHasher;
        _generator = generator;
        _ttl = ttl;
        _timeProvider = timeProvider;
    }

    public CreatedUserAccount CreateUserAccount(string normalizedEmail, string trimmedName, string credentialMode, PlatformRole platformRole = PlatformRole.NONE)
    {
        var password = _generator.Generate(credentialMode);
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.Add(_ttl.Value);
        var userId = Guid.CreateVersion7(now);

        _dbContext.UserAccounts.Add(new UserAccount
        {
            Id = userId,
            Email = normalizedEmail,
            Name = trimmedName,
            PasswordHash = _passwordHasher.HashPassword(password),
            Status = UserStatus.ACTIVE,
            PlatformRole = platformRole,
            FailedLoginAttempts = 0,
            LockedUntil = null,
            MustChangePassword = true,
            TemporaryPasswordExpiresAt = expiresAt,
            CreatedAt = now,
            UpdatedAt = now
        });

        return new CreatedUserAccount(userId, password, expiresAt);
    }

    public GeneratedPassword GenerateTemporaryPassword()
    {
        var password = _generator.Generate(CredentialModeTemporaryPassword);
        return new GeneratedPassword(password, _passwordHasher.HashPassword(password));
    }

    public async Task<ReissueResult> ReissueTemporaryPasswordAsync(Guid userId, GeneratedPassword password, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.Add(_ttl.Value);

        // Compare-and-set: só muda se a troca ainda está pendente e a C1 permite a reemissão (nem suspensa, nem excluída).
        var updated = await _dbContext.UserAccounts
            .Where(u => u.Id == userId && u.MustChangePassword)
            .Where(AccountStatusRule.CanBeReactivatedFilter(ReactivationPath.TemporaryPasswordReissue))
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PasswordHash, password.Hash)
                .SetProperty(u => u.TemporaryPasswordExpiresAt, expiresAt)
                .SetProperty(u => u.FailedLoginAttempts, 0)
                .SetProperty(u => u.LoginFailures, (string?)null)
                .SetProperty(u => u.Status, UserStatus.ACTIVE)
                .SetProperty(u => u.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(u => u.UpdatedAt, now),
                cancellationToken);

        if (updated == 1)
        {
            return new ReissueResult(ReissueOutcome.Ok, password.Password, expiresAt);
        }

        var current = await _dbContext.UserAccounts
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.Status })
            .FirstOrDefaultAsync(cancellationToken);

        // Conta excluída não aparece nas rotas de gestão: responde como inexistente (ERR-CTX-008, RT-6).
        if (current == null || !AccountStatusRule.AppearsInListing(current.Status))
        {
            return new ReissueResult(ReissueOutcome.NotFound, null, null);
        }

        return !AccountStatusRule.CanBeReactivated(current.Status, ReactivationPath.TemporaryPasswordReissue)
            ? new ReissueResult(ReissueOutcome.Suspended, null, null)
            : new ReissueResult(ReissueOutcome.NotPending, null, null);
    }
}
