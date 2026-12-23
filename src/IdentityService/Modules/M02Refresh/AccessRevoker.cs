using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M02Refresh.Interface;

namespace IdentityService.Modules.M02Refresh;

public class AccessRevoker : IAccessRevoker
{
    private readonly ISessionStore _sessionStore;
    private readonly IDenylist _denylist;
    private readonly IUserCodeStore _codeStore;

    public AccessRevoker(ISessionStore sessionStore, IDenylist denylist, IUserCodeStore codeStore)
    {
        _sessionStore = sessionStore;
        _denylist = denylist;
        _codeStore = codeStore;
    }

    public async Task<int> RevokeAsync(
        RevocationOperation operation,
        Guid userId,
        Guid? familyId = null,
        CancellationToken cancellationToken = default)
    {
        var rule = RevocationMatrix.For(operation);

        var keepsFamily = operation == RevocationOperation.OtherFamilies;
        if ((rule.RefreshSingleFamily || keepsFamily) && familyId is null)
        {
            throw new ArgumentException("familyId é obrigatório para revogar ou preservar uma família.", nameof(familyId));
        }

        var families = rule.RefreshSingleFamily
            ? Math.Min(1, await _sessionStore.RevokeFamilyAsync(familyId!.Value, cancellationToken))
            : await _sessionStore.RevokeByUserAsync(userId, cancellationToken, keepsFamily ? familyId : null);

        if (rule.WritesDenylist)
        {
            // Antes do commit: se o Redis falhar a exceção sobe e a transação desfaz (falha fechada).
            await _denylist.BlockUserAsync(userId, cancellationToken);
        }

        // Troca de e-mail pedida antes do corte não pode ser confirmada depois (ADR-27 §2.5). A conta já está travada.
        if (operation == RevocationOperation.UserEverywhere &&
            await _codeStore.ReadAsync(UserCodeFamily.EmailChange, userId) is { } pending)
        {
            await _codeStore.ConsumeAsync(UserCodeFamily.EmailChange, userId, pending);
        }

        IdentityTelemetry.SessionsRevoked(operation switch
        {
            RevocationOperation.UserEverywhere => "user_everywhere",
            RevocationOperation.OwnFamily => "own_family",
            RevocationOperation.OtherFamilies => "other_families",
            _ => "family_by_admin"
        }, families);

        return families;
    }
}
