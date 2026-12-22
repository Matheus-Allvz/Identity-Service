using System.Text.RegularExpressions;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-021: teste de arquitetura (b) do TDD §7 (RT-3, RT-8). Toda rota de escrita (POST, PUT, PATCH,
/// DELETE) registrada num <c>ModuleRegistration</c> tem de estar na lista das rotas novas da gestão de usuários, e então
/// o handler precisa passar pelo C14 (<c>WriteGuard.Require*</c>, a autorização comum de EP-41/42 ou de EP-43, ou a do
/// próprio EP-17), ou estar na lista fechada das rotas anteriores à gestão. Uma rota de escrita
/// nova que não esteja em nenhuma das duas listas, ou que esteja na lista nova sem o guarda, quebra este teste.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
public class ArquiteturaEscritaTests
{
    // Rotas novas da gestão de usuários: handlers de EP-28 a EP-35, EP-37 e EP-38.
    private static readonly HashSet<string> GuardedHandlers = new(StringComparer.Ordinal)
    {
        "SetMemberRolesEndpoint",   // EP-28
        "RemoveMemberEndpoint",     // EP-29
        "DeleteUserEndpoint",       // EP-30
        "RestoreUserEndpoint",      // EP-31
        "UpdateMemberEndpoint",     // EP-32
        "UpdateUserEndpoint",       // EP-33
        "RequestEmailChangeEndpoint", // EP-34
        "ConfirmEmailChangeEndpoint", // EP-35
        "RevokeSessionEndpoint",    // EP-41
        "RevokeAllSessionsEndpoint", // EP-42
        "UnlockUserEndpoint",       // EP-37
        "SetMemberStatusEndpoint",  // EP-38
        "AnonymizationRequestEndpoint", // EP-46
        "AnonymizeUserEndpoint",    // EP-47
        "ResendInviteEndpoint",     // EP-43
    };

    // Rotas de escrita que já existiam antes da gestão de usuários (fora do escopo do C14 desta fase) ou que são
    // autenticação/sessão do próprio usuário. Handler novo de escrita não entra aqui: entra em GuardedHandlers.
    private static readonly HashSet<string> LegacyHandlers = new(StringComparer.Ordinal)
    {
        "LoginEndpoint", "ChangePasswordEndpoint", "RefreshEndpoint", "SwitchContextEndpoint",
        "LogoutEndpoint", "RequestPasswordResetEndpoint", "ConfirmPasswordResetEndpoint", "AcceptInviteEndpoint",
        "CreatePlatformUserEndpoint", "ReissuePlatformUserPasswordEndpoint",
        "CreateTenantEndpoint", "CreateEconomicGroupEndpoint", "TenantStatusEndpoint", "UserStatusEndpoint",
        "AddMemberEndpoint", "CreateUserEndpoint", "ReissueTemporaryPasswordEndpoint",
    };

    private static readonly Regex WriteRoute = new(
        @"\.Map(?:Post|Put|Patch|Delete)\(\s*[^,]+,\s*(\w+)\.HandleAsync", RegexOptions.Compiled);

    private static readonly Regex PassesGuard = new(
        @"WriteGuard\.Require(?:TenantAdmin|PlatformAdmin|Self)\(|(?:RevokeSessionsAuth|ReissueTemporaryPasswordEndpoint)\.AuthorizeAsync\(",
        RegexOptions.Compiled);

    // EP-17 autoriza no próprio handler (PLATFORM_ADMIN ou TENANT_ADMIN com usuario:suspender).
    private static readonly Regex UnlockGuard = new(@"WriteGuard\.IsPlatformAdmin\(", RegexOptions.Compiled);

    [Fact]
    public void Toda_rota_de_escrita_nova_passa_pelo_C14()
    {
        var root = FindRepoRoot();
        var modules = Path.Combine(root, "src", "IdentityService", "Modules");
        var handlersFound = new HashSet<string>(StringComparer.Ordinal);
        var violations = new List<string>();

        var registrations = Directory.EnumerateFiles(modules, "*Registration.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar));
        foreach (var registration in registrations)
        {
            foreach (Match m in WriteRoute.Matches(File.ReadAllText(registration)))
            {
                var handler = m.Groups[1].Value;
                handlersFound.Add(handler);
                if (LegacyHandlers.Contains(handler))
                    continue;
                if (!GuardedHandlers.Contains(handler))
                {
                    violations.Add($"{handler}: rota de escrita fora das listas (nova rota sem C14?)");
                    continue;
                }

                var file = Directory.EnumerateFiles(modules, handler + ".cs", SearchOption.AllDirectories).SingleOrDefault();
                if (file is null || !(handler == "UnlockUserEndpoint" ? UnlockGuard : PassesGuard).IsMatch(File.ReadAllText(file)))
                    violations.Add($"{handler}: não chama o guarda de escrita");
            }
        }

        // Toda rota nova da lista tem de estar mesmo registrada (evita lista velha ou regex que não acha nada).
        var notRegistered = GuardedHandlers.Where(h => !handlersFound.Contains(h)).ToList();
        violations.AddRange(notRegistered.Select(h => $"{h}: está na lista mas não é registrado como rota de escrita"));

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("WriteGuard.RequireTenantAdmin(authContext, tenantId, PermissionCatalog.MembroEditar);", true)]
    [InlineData("WriteGuard.RequirePlatformAdmin(authContext);", true)]
    [InlineData("var isPlatformAdmin = WriteGuard.IsPlatformAdmin(authContext);", false)]
    [InlineData("await RevokeSessionsAuth.AuthorizeAsync(targetUserId, dbContext, authContext, ct);", true)]
    [InlineData("throw RevokeSessionsAuth.NotFound();", false)]
    [InlineData("authContext.AuthorizeTenantWrite(tenantId);", false)]
    public void Detector_reconhece_o_guarda(string code, bool expected) =>
        Assert.Equal(expected, PassesGuard.IsMatch(code));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IdentityService.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Raiz do repositório não encontrada.");
    }
}
