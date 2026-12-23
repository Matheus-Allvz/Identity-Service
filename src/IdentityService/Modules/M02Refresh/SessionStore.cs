using System.Security.Cryptography;
using System.Text;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace IdentityService.Modules.M02Refresh;

public class SessionStore : ISessionStore
{
    private readonly IdentityDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public SessionStore(IdentityDbContext dbContext, TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public Task<NewSession> CreateFamilyAsync(Guid userId, string? originIp, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var randomBytes = RandomNumberGenerator.GetBytes(32);
        var refreshToken = Base64UrlEncoder.Encode(randomBytes);
        var tokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));

        var familyId = Guid.CreateVersion7(now);
        var expiresAt = now.AddSeconds(604800);

        var entity = new RefreshToken
        {
            Id = Guid.CreateVersion7(now),
            FamilyId = familyId,
            UserId = userId,
            TokenHash = tokenHash,
            Status = RefreshTokenStatus.ACTIVE,
            ReplacedById = null,
            // Origem da sessão = IP do login (REQ-012, premissa Q-2); copiada a cada rotação.
            OriginIp = originIp,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            ConsumedAt = null,
            RevokedAt = null
        };

        _dbContext.RefreshTokens.Add(entity);
        return Task.FromResult(new NewSession(refreshToken, familyId, expiresAt));
    }

    public async Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default)
    {
        var userId = await _dbContext.RefreshTokens
            .Where(r => r.FamilyId == familyId)
            .Select(r => (Guid?)r.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        if (userId == null)
        {
            return 0;
        }

        // Sem a trava, um token emitido no meio da revogação ficaria ativo.
        await _dbContext.LockUserAccountAsync(userId.Value, cancellationToken);
        var now = _timeProvider.GetUtcNow();
        return await _dbContext.RefreshTokens
            .Where(r => r.FamilyId == familyId && (r.Status == RefreshTokenStatus.ACTIVE || r.Status == RefreshTokenStatus.CONSUMED))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, RefreshTokenStatus.REVOKED)
                .SetProperty(r => r.RevokedAt, now),
                cancellationToken);
    }

    public async Task<int> RevokeByUserAsync(Guid userId, CancellationToken cancellationToken = default, Guid? keepFamilyId = null)
    {
        await _dbContext.LockUserAccountAsync(userId, cancellationToken);
        var now = _timeProvider.GetUtcNow();
        var live = _dbContext.RefreshTokens
            .Where(r => r.UserId == userId && (r.Status == RefreshTokenStatus.ACTIVE || r.Status == RefreshTokenStatus.CONSUMED));
        if (keepFamilyId is { } keep)
        {
            live = live.Where(r => r.FamilyId != keep);
        }

        // Conta famílias (sessões), não linhas: uma família que girou N vezes tem N+1 linhas.
        var families = await live.Select(r => r.FamilyId).Distinct().CountAsync(cancellationToken);
        await live.ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, RefreshTokenStatus.REVOKED)
            .SetProperty(r => r.RevokedAt, now),
            cancellationToken);
        return families;
    }
}
