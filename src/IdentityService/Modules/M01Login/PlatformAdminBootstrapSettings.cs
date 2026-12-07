using IdentityService.Modules.M00Transversal.Errors;
using Microsoft.Extensions.Configuration;

namespace IdentityService.Modules.M01Login;

/// <summary>Resultado da leitura das variáveis do primeiro admin (NEW-10).</summary>
public enum PlatformAdminBootstrapStatus
{
    /// <summary>Nenhuma das duas variáveis obrigatórias foi definida: o serviço sobe como hoje.</summary>
    NotConfigured,

    /// <summary>E-mail e hash válidos.</summary>
    Valid,

    /// <summary>Configuração inválida (variável faltando ou com valor fora da regra).</summary>
    Invalid
}

/// <summary>
/// Variáveis do primeiro admin da plataforma: <c>PLATFORM_ADMIN_BOOTSTRAP_EMAIL</c>,
/// <c>PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH</c> e <c>PLATFORM_ADMIN_BOOTSTRAP_NAME</c> (opcional). Nenhuma mensagem de
/// motivo contém o valor de variável alguma (e-mail, nome ou hash): só o nome da variável e a regra violada.
/// </summary>
public sealed record PlatformAdminBootstrapSettings(
    PlatformAdminBootstrapStatus Status,
    string? Email,
    string? PasswordHash,
    string? Name,
    IReadOnlyList<(string Variable, string Reason)> Problems)
{
    public const string EmailVariable = "PLATFORM_ADMIN_BOOTSTRAP_EMAIL";
    public const string PasswordHashVariable = "PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH";
    public const string NameVariable = "PLATFORM_ADMIN_BOOTSTRAP_NAME";
    public const string DefaultName = "Administrador da plataforma";
    public const int MinNameLength = 2;
    public const int MaxNameLength = 160;

    public bool IsValid => Status == PlatformAdminBootstrapStatus.Valid;

    /// <summary>Texto para log ou mensagem fatal: só nomes de variáveis e regras, nunca valores.</summary>
    public string Describe() => Problems.Count == 0
        ? string.Empty
        : string.Join("; ", Problems.Select(p => $"{p.Variable}: {p.Reason}"));

    public static PlatformAdminBootstrapSettings Resolve(IConfiguration configuration)
    {
        var rawEmail = Read(configuration, EmailVariable);
        var rawHash = Read(configuration, PasswordHashVariable);
        var rawName = Read(configuration, NameVariable);

        // Sem as duas obrigatórias: nada a fazer (o nome sozinho não conta).
        if (rawEmail is null && rawHash is null)
        {
            return new PlatformAdminBootstrapSettings(PlatformAdminBootstrapStatus.NotConfigured, null, null, null, []);
        }

        var problems = new List<(string, string)>();

        string? email = null;
        if (rawEmail is null)
        {
            problems.Add((EmailVariable, "obrigatória quando " + PasswordHashVariable + " está definida"));
        }
        else if (!TryNormalizeEmail(rawEmail, out email))
        {
            problems.Add((EmailVariable, "e-mail inválido (5 a 320 caracteres, endereço válido)"));
        }

        string? hash = null;
        if (rawHash is null)
        {
            problems.Add((PasswordHashVariable, "obrigatória quando " + EmailVariable + " está definida"));
        }
        else if (!PasswordHasher.TryParse(rawHash, out _, out _))
        {
            problems.Add((PasswordHashVariable, "fora do formato $argon2id$v=19$m=19456,t=2,p=1$<sal>$<hash>"));
        }
        else
        {
            hash = rawHash;
        }

        var name = DefaultName;
        if (rawName is not null)
        {
            if (rawName.Length is < MinNameLength or > MaxNameLength)
            {
                problems.Add((NameVariable, $"deve ter de {MinNameLength} a {MaxNameLength} caracteres"));
            }
            else
            {
                name = rawName;
            }
        }

        if (problems.Count > 0)
        {
            return new PlatformAdminBootstrapSettings(PlatformAdminBootstrapStatus.Invalid, null, null, null, problems);
        }

        return new PlatformAdminBootstrapSettings(PlatformAdminBootstrapStatus.Valid, email, hash, name, []);
    }

    // Branco ou ausente = não definida; senão o valor aparado (o hash e o nome seguem a regra de trim() do cadastro).
    private static string? Read(IConfiguration configuration, string variable)
    {
        var raw = configuration[variable];
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    // Mesma regra do EP-15 (trim, 5 a 320, endereço válido e igual ao interpretado) e minúsculas.
    private static bool TryNormalizeEmail(string rawEmail, out string? email)
    {
        try
        {
            email = CredentialFormat.ValidateEmail(rawEmail).ToLowerInvariant();
            return true;
        }
        catch (ApiErrorException)
        {
            email = null;
            return false;
        }
    }
}
