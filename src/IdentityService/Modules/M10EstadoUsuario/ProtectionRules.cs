using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M11Esquema.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M10EstadoUsuario;

/// <summary>Peças comuns das regras de proteção da conta (TDD §4.6.3, RT-4).</summary>
public static class ProtectionRules
{
    /// <summary>A regra "não piora": só recusa quando havia ao menos um e passaria a zero.</summary>
    public static bool LeavesNone(int before, int after) => before > 0 && after <= 0;

    /// <summary>Monta o <c>409 ERR-CTX-009</c> e conta a recusa por regra (T-049, <c>identity.protection_refused</c>).</summary>
    public static ApiErrorException Refuse(string rule)
    {
        IdentityTelemetry.ProtectionRefused(rule);
        return new("ERR-CTX-009", "Operação recusada por regra de proteção da conta");
    }

    internal static void RequireTransaction(IdentityDbContext db)
    {
        // Fora de transação a trava de transação sairia na hora e a contagem não protegeria nada.
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A proteção de \"último\" exige uma transação aberta.");
    }
}
