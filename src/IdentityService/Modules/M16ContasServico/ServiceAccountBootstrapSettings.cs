using System.Text.RegularExpressions;
using IdentityService.Modules.M01Login;

namespace IdentityService.Modules.M16ContasServico;

/// <summary>Resultado da leitura das variáveis das contas de serviço criadas na subida (T-015, D-35).</summary>
public enum ServiceAccountBootstrapStatus
{
    /// <summary>Nenhuma variável <c>SERVICE_ACCOUNT_BOOTSTRAP_1_*</c>: nada a fazer.</summary>
    NotConfigured,

    /// <summary>Todas as contas lidas estão no formato certo.</summary>
    Valid,

    /// <summary>Formato errado ou <c>&lt;n&gt;</c> incompleto.</summary>
    Invalid
}

/// <summary>Uma conta descrita por <c>SERVICE_ACCOUNT_BOOTSTRAP_&lt;n&gt;_*</c>.</summary>
public sealed record ServiceAccountBootstrapEntry(int Index, string ClientId, Guid TenantId, Guid RoleId, string SecretHash)
{
    public string TenantIdVariable => ServiceAccountBootstrapSettings.Variable(Index, ServiceAccountBootstrapSettings.TenantIdSuffix);
    public string RoleIdVariable => ServiceAccountBootstrapSettings.Variable(Index, ServiceAccountBootstrapSettings.RoleIdSuffix);
}

/// <summary>
/// Variáveis numeradas <c>SERVICE_ACCOUNT_BOOTSTRAP_&lt;n&gt;_CLIENT_ID</c>, <c>_TENANT_ID</c>, <c>_ROLE_ID</c> e
/// <c>_SECRET_HASH</c>, com <c>&lt;n&gt;</c> a partir de 1; a leitura para no primeiro <c>&lt;n&gt;</c> sem nenhuma das
/// quatro. Nenhuma mensagem de motivo contém o valor de variável alguma: só o nome da variável e a regra violada.
/// </summary>
public sealed partial record ServiceAccountBootstrapSettings(
    ServiceAccountBootstrapStatus Status,
    IReadOnlyList<ServiceAccountBootstrapEntry> Entries,
    IReadOnlyList<(string Variable, string Reason)> Problems)
{
    public const string Prefix = "SERVICE_ACCOUNT_BOOTSTRAP_";
    public const string ClientIdSuffix = "CLIENT_ID";
    public const string TenantIdSuffix = "TENANT_ID";
    public const string RoleIdSuffix = "ROLE_ID";
    public const string SecretHashSuffix = "SECRET_HASH";

    // Mesma regra do CHECK ck_service_account_client_id.
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ClientIdPattern();

    public static string Variable(int index, string suffix) => $"{Prefix}{index}_{suffix}";

    /// <summary>Texto para log ou mensagem fatal: só nomes de variáveis e regras, nunca valores.</summary>
    public string Describe() => string.Join("; ", Problems.Select(p => $"{p.Variable}: {p.Reason}"));

    public static ServiceAccountBootstrapSettings Resolve(IConfiguration configuration)
    {
        var entries = new List<ServiceAccountBootstrapEntry>();
        var problems = new List<(string, string)>();

        for (var index = 1; ; index++)
        {
            var clientIdVariable = Variable(index, ClientIdSuffix);
            var tenantIdVariable = Variable(index, TenantIdSuffix);
            var roleIdVariable = Variable(index, RoleIdSuffix);
            var hashVariable = Variable(index, SecretHashSuffix);

            var rawClientId = Read(configuration, clientIdVariable);
            var rawTenantId = Read(configuration, tenantIdVariable);
            var rawRoleId = Read(configuration, roleIdVariable);
            var rawHash = Read(configuration, hashVariable);

            if (rawClientId is null && rawTenantId is null && rawRoleId is null && rawHash is null)
            {
                break;
            }

            var before = problems.Count;

            if (rawClientId is null)
            {
                problems.Add((clientIdVariable, "obrigatória (conta incompleta)"));
            }
            else if (!ClientIdPattern().IsMatch(rawClientId))
            {
                problems.Add((clientIdVariable, "fora do formato ^[a-z0-9][a-z0-9-]{2,63}$"));
            }

            var tenantId = ParseGuid(rawTenantId, tenantIdVariable, problems);
            var roleId = ParseGuid(rawRoleId, roleIdVariable, problems);

            if (rawHash is null)
            {
                problems.Add((hashVariable, "obrigatória (conta incompleta)"));
            }
            else if (!PasswordHasher.TryParse(rawHash, out _, out _))
            {
                problems.Add((hashVariable, "fora do formato $argon2id$v=19$m=19456,t=2,p=1$<sal>$<hash>"));
            }

            if (problems.Count == before)
            {
                if (entries.Any(e => e.ClientId == rawClientId))
                {
                    problems.Add((clientIdVariable, "client_id repetido em outra conta das variáveis"));
                }
                else
                {
                    entries.Add(new ServiceAccountBootstrapEntry(index, rawClientId!, tenantId, roleId, rawHash!));
                }
            }
        }

        if (problems.Count > 0)
        {
            return new ServiceAccountBootstrapSettings(ServiceAccountBootstrapStatus.Invalid, [], problems);
        }

        return entries.Count == 0
            ? new ServiceAccountBootstrapSettings(ServiceAccountBootstrapStatus.NotConfigured, [], [])
            : new ServiceAccountBootstrapSettings(ServiceAccountBootstrapStatus.Valid, entries, []);
    }

    private static Guid ParseGuid(string? raw, string variable, List<(string, string)> problems)
    {
        if (raw is null)
        {
            problems.Add((variable, "obrigatória (conta incompleta)"));
            return Guid.Empty;
        }

        if (!Guid.TryParseExact(raw, "D", out var value) || value == Guid.Empty)
        {
            problems.Add((variable, "UUID inválido"));
            return Guid.Empty;
        }

        return value;
    }

    // Branco ou ausente = não definida; senão o valor aparado.
    private static string? Read(IConfiguration configuration, string variable)
    {
        var raw = configuration[variable];
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }
}
