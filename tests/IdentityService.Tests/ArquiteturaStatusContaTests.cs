using System.Text.RegularExpressions;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-008: teste de arquitetura (a) do TDD §7. Segunda camada do ADR-19 (R2): comparar ou gravar
/// o status da conta (<c>UserStatus</c>) só pode acontecer nos arquivos da lista fechada abaixo. Um caminho novo que
/// decida status por conta própria pode esquecer o <c>DELETED</c> e reativar uma conta excluída; quem precisar decidir
/// status usa a C1 (<c>AccountStatusRule</c>). Arquivo novo na lista exige mudar este teste, e a mudança fica visível
/// na revisão.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
public class ArquiteturaStatusContaTests
{
    private const string M01 = "src/IdentityService/Modules/M01Login/";
    private const string M11 = "src/IdentityService/Modules/M11Esquema/Persistence/";

    /// <summary>
    /// Lista fechada (TDD §4.6.1): C1, C2, gravador do PATCH global, criação de conta, mapeamento do esquema e texto
    /// dos eventos. Além deles, os pontos do inventário da RFC-001 que já gravam a trava de senha (ACTIVE ↔ LOCKED)
    /// e decidem antes pela C1 (T-006), cada um com teste de conta DELETED.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> AllowedFiles = new Dictionary<string, string>
    {
        // C1 — regra única de status.
        [M01 + "AccountStatusRule.cs"] = "C1: regra única de status",
        // C2 — gravador do ciclo de vida (único que grava DELETED).
        [M01 + "UserAccountLifecycleWriter.cs"] = "C2: gravador do ciclo de vida da conta",
        // Gravador do PATCH de status global (M10 chama por aqui).
        [M01 + "UserAccountStatusWriter.cs"] = "gravador do PATCH de status global",
        // Criação de conta (INSERT ACTIVE). A reemissão de senha temporária mora no mesmo arquivo e grava ACTIVE
        // só depois do filtro da C1 (CanBeReactivatedFilter).
        [M01 + "UserAccountProvisioner.cs"] = "criação de conta; reemissão guardada pela C1",
        [M01 + "PlatformAdminBootstrapper.cs"] = "criação da conta do admin da plataforma",
        // Mapeamento do esquema.
        [M11 + "IdentityDbContext.cs"] = "mapeamento do esquema",
        [M11 + "Entities/UserAccount.cs"] = "mapeamento do esquema",
        [M11 + "Enums/UserStatus.cs"] = "definição do enum",
        // Texto dos eventos (status como texto no payload).
        ["src/IdentityService/Modules/M14Eventos/EventOutbox.cs"] = "texto dos eventos",
        // Trava de senha (ACTIVE ↔ LOCKED): pontos 1 a 7 do inventário, decididos antes pela C1 (T-006).
        [M01 + "LoginEndpoint.cs"] = "destrava LOCKED vencido; DELETED barrado antes pela C1",
        [M01 + "ChangePasswordEndpoint.cs"] = "destrava LOCKED vencido; DELETED barrado antes pela C1",
        [M01 + "CredentialFailureHandler.cs"] = "5ª falha grava LOCKED; só conta falha se a C1 permitir",
        [M01 + "PasswordReset/ConfirmPasswordResetEndpoint.cs"] = "reset destrava LOCKED; filtro da C1 na mesma gravação",
        // PATCH por grupo: compara o status pedido na requisição (não o da conta) para decidir a revogação.
        ["src/IdentityService/Modules/M10EstadoUsuario/UserStatusEndpoint.cs"] = "compara o status pedido, não o gravado",
        // Vieram das trilhas A/C (T-012 a T-014), escritos sem este teste no tronco. Só leem; trocar pelos filtros da C1
        // fica como sugestão para a integração da fase.
        ["src/IdentityService/Modules/M05Membros/ListMembersEndpoint.cs"] = "EP-26: filtro fixo status <> DELETED (AC-001.8), só leitura",
        ["src/IdentityService/Modules/M05Membros/GetMemberEndpoint.cs"] = "EP-27: DELETED responde 404 (AC-002.4), só leitura",
        ["src/IdentityService/Modules/M05Membros/MemberProtection.cs"] = "contagem de admin do tenant: usuário ACTIVE/LOCKED (§4.6.3), só leitura",
        ["src/IdentityService/Modules/M10EstadoUsuario/PlatformAdminProtection.cs"] = "contagem de PLATFORM_ADMIN ativo ACTIVE/LOCKED (§4.6.3), só leitura",
    };

    private static readonly Regex StatusLiteral =
        new(@"\bUserStatus\.(ACTIVE|LOCKED|SUSPENDED|DELETED)\b", RegexOptions.Compiled);

    // Comparação ou gravação de uma propriedade Status, mesmo sem literal (variável, SetProperty, switch).
    private static readonly Regex StatusAccess = new(
        @"\.Status\s*(==|!=|=(?![=>]))|\.Status\s+(is|switch)\b|switch\s*\(\s*[\w.]*\.Status\s*\)|=>\s*\w+\.Status\s*,",
        RegexOptions.Compiled);

    // Status de outras entidades (tenant, grupo, vínculo, refresh, outbox, configurações) não entra na regra.
    private static readonly Regex OtherStatusEnum = new(
        @"\b(EntityStatus|RefreshTokenStatus|OutboxStatus|PersistenceStatus|\w+BootstrapStatus)\.",
        RegexOptions.Compiled);

    // SQL escrito à mão sobre o status de user_account.
    private static readonly Regex RawSqlUserAccount = new(@"user_account(?!_)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RawSqlStatus = new(@"\bstatus\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [Fact]
    public void Status_da_conta_so_e_comparado_ou_gravado_nos_arquivos_da_lista_fechada()
    {
        var root = FindRepoRoot();
        var violations = new List<string>();

        foreach (var file in SourceFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (AllowedFiles.ContainsKey(relative))
            {
                continue;
            }

            foreach (var hit in FindStatusDecisions(File.ReadAllText(file)))
            {
                violations.Add($"{relative}:{hit.Line}: {hit.Text}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "Comparação ou gravação de status da conta fora da lista fechada (use a C1, AccountStatusRule; " +
            "arquivo novo na lista exige mudar ArquiteturaStatusContaTests):" + Environment.NewLine +
            string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Todo_arquivo_da_lista_fechada_existe()
    {
        var root = FindRepoRoot();
        var missing = AllowedFiles.Keys.Where(f => !File.Exists(Path.Combine(root, f))).ToList();
        Assert.True(missing.Count == 0, "Arquivo da lista fechada não existe mais (tirar da lista): " + string.Join(", ", missing));
    }

    [Theory]
    [InlineData("if (user.Status == UserStatus.ACTIVE) { }")]
    [InlineData("if (user.Status != UserStatus.DELETED) return;")]
    [InlineData("user.Status = UserStatus.ACTIVE;")]
    [InlineData("var ok = user.Status is UserStatus.LOCKED or UserStatus.SUSPENDED;")]
    [InlineData("    UserStatus.SUSPENDED => true,")]
    [InlineData(".SetProperty(u => u.Status, UserStatus.ACTIVE)")]
    [InlineData("UserAccount a; a.Status = novoStatus;")]
    [InlineData("UserAccount a; .SetProperty(u => u.Status, novo)")]
    [InlineData("UserAccount a; switch (a.Status) { }")]
    [InlineData("UserAccount a; var x = a.Status switch { _ => 1 };")]
    [InlineData("UserAccount a; if (a.Status == atual) { }")]
    [InlineData("\"UPDATE user_account SET status = 'ACTIVE' WHERE id = @id\"")]
    public void Detector_acha_comparacao_ou_gravacao_de_status(string code)
    {
        Assert.NotEmpty(FindStatusDecisions(code));
    }

    [Theory]
    [InlineData("if (!AccountStatusRule.CanUseSession(user.Status)) return;")]
    [InlineData("UserAccount a; if (tenant.Status == EntityStatus.SUSPENDED) { }")]
    [InlineData("UserAccount a; .Where(r => r.Status == RefreshTokenStatus.ACTIVE)")]
    [InlineData("UserAccount a; message.Status = OutboxStatus.PUBLISHED;")]
    [InlineData("UserAccount a; if (settings.Status == PlatformAdminBootstrapStatus.Invalid) { }")]
    [InlineData("tenant.Status = status;")]
    [InlineData("// user.Status = UserStatus.ACTIVE; (comentário)")]
    [InlineData("/// <c>UserStatus.DELETED</c> na documentação")]
    [InlineData("\"SELECT * FROM refresh_token WHERE status = 'ACTIVE'\"")]
    public void Detector_ignora_o_que_nao_decide_status_da_conta(string code)
    {
        Assert.Empty(FindStatusDecisions(code));
    }

    private static IReadOnlyList<(int Line, string Text)> FindStatusDecisions(string source)
    {
        // As regras sem literal só valem em arquivos que lidam com a conta; evita falso positivo em tenant, refresh etc.
        var touchesAccount = source.Contains("UserAccount", StringComparison.Ordinal);
        var hits = new List<(int, string)>();
        var lines = source.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal))
            {
                continue;
            }

            var found = StatusLiteral.IsMatch(line)
                || (touchesAccount && StatusAccess.IsMatch(line) && !OtherStatusEnum.IsMatch(line))
                || (RawSqlUserAccount.IsMatch(line) && RawSqlStatus.IsMatch(line));

            if (found)
            {
                hits.Add((i + 1, trimmed));
            }
        }

        return hits;
    }

    private static IEnumerable<string> SourceFiles(string root)
    {
        var src = Path.Combine(root, "src");
        return Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f =>
            {
                var parts = Path.GetRelativePath(src, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                // Migrações são histórico gerado do esquema; obj/bin são saída de build.
                return !parts.Any(p => p is "obj" or "bin" or "Migrations");
            });
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IdentityService.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Raiz do repositório não encontrada.");
    }
}
