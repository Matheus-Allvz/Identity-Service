using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-003: código <c>ERR-CTX-009</c> (RT-7), catálogo fixo de permissões por escopo (TDD §4.6.9) e
/// classificação das chaves de <c>metadata</c> de auditoria por tipo (RT-8; teste de arquitetura (c) do TDD §7).
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
public class M00GestaoUsuariosCatalogosTests
{
    private const string ProtectionTitle = "Operação recusada por regra de proteção da conta ou do tenant";

    private static readonly AuditEventType[] NewAuditTypes =
    [
        AuditEventType.MEMBER_ROLES_CHANGED, AuditEventType.MEMBER_REMOVED, AuditEventType.MEMBER_UPDATED,
        AuditEventType.MEMBER_STATUS_CHANGED, AuditEventType.USER_DELETED, AuditEventType.USER_RESTORED,
        AuditEventType.USER_UPDATED, AuditEventType.EMAIL_CHANGE_REQUESTED, AuditEventType.USER_UNLOCKED,
        AuditEventType.SESSION_REVOKED, AuditEventType.SESSIONS_LISTED, AuditEventType.ROLE_CREATED,
        AuditEventType.ROLE_UPDATED, AuditEventType.ROLE_DELETED, AuditEventType.INVITE_SENT,
        AuditEventType.INVITE_ACCEPTED, AuditEventType.ANONYMIZATION_REQUESTED, AuditEventType.USER_ANONYMIZED,
        AuditEventType.DATA_EXPORTED, AuditEventType.MEMBER_SESSIONS_REVOKED,
    ];

    // ---------- ERR-CTX-009 ----------

    [Fact]
    public void RT_7_ErrCtx009_Eh409ComOTituloDeProtecao()
    {
        Assert.Equal((409, ProtectionTitle), ErrorCatalog.GetInfo("ERR-CTX-009"));
    }

    [Fact]
    public void RT_7_NenhumOutroCodigo_ReaproveitadoParaProtecao()
    {
        var catalog = ReadCatalog();

        // Só ERR-CTX-009 tem o título de proteção, e os únicos 409 são o conflito de unicidade e a proteção.
        Assert.Equal(["ERR-CTX-009"], catalog.Where(c => c.Value.Title == ProtectionTitle).Select(c => c.Key));
        Assert.Equal(["ERR-CTX-005", "ERR-CTX-009"], catalog.Where(c => c.Value.Status == 409).Select(c => c.Key).Order());
        // Os códigos existentes não mudaram de status.
        Assert.Equal(409, catalog["ERR-CTX-005"].Status);
        Assert.Equal(404, catalog["ERR-CTX-008"].Status);
        Assert.Equal(403, catalog["ERR-CTX-007"].Status);
    }

    private static Dictionary<string, (int Status, string Title)> ReadCatalog()
    {
        var field = typeof(ErrorCatalog).GetField("Catalog", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        return (Dictionary<string, (int Status, string Title)>)field!.GetValue(null)!;
    }

    // ---------- Catálogo de permissões ----------

    [Fact]
    public void REQ_013_CatalogoDePermissoes_IgualAoTddPorEscopo()
    {
        Assert.Equal(4, PermissionCatalog.ByScope.Count);
        AssertSet(["demanda:criar", "demanda:listar", "leilao:participar", "pedido:visualizar"],
            PermissionCatalog.ByScope[OperationalScope.BUYER]);
        AssertSet(["estoque:atualizar", "fornecimento:publicar", "leilao:lance", "pedido:confirmar"],
            PermissionCatalog.ByScope[OperationalScope.SUPPLIER]);
        AssertSet(["frete:cotar", "frete:visualizar", "transportadora:configurar"],
            PermissionCatalog.ByScope[OperationalScope.CARRIER]);
        AssertSet(["mapa:visualizar", "membro:listar", "membro:vincular", "membro:editar", "membro:remover", "tenant:criar",
                "tenant:listar", "usuario:criar", "usuario:suspender", "auditoria:ler", "papel:gerenciar"],
            PermissionCatalog.ByScope[OperationalScope.TENANT_ADMIN]);
    }

    [Fact]
    public void REQ_013_CatalogoDePermissoes_NovasSoNoAdminEFormatoAceitoPeloBanco()
    {
        AssertSet(["membro:editar", "membro:remover", "auditoria:ler", "papel:gerenciar"], PermissionCatalog.NewPermissions);
        Assert.All(PermissionCatalog.NewPermissions, p => Assert.True(PermissionCatalog.IsAllowed(OperationalScope.TENANT_ADMIN, p)));
        Assert.All(PermissionCatalog.NewPermissions, p => Assert.False(PermissionCatalog.IsAllowed(OperationalScope.BUYER, p)));

        // Nenhuma permissão em dois escopos; todas no formato do ck_role_permissions.
        var all = PermissionCatalog.ByScope.Values.SelectMany(s => s).ToList();
        Assert.Equal(all.Count, all.Distinct(StringComparer.Ordinal).Count());
        Assert.All(all, p => Assert.Matches(new Regex("^[a-z_]+:[a-z_]+$"), p));

        // Comparação exata: maiúsculas, permissão de outro escopo e inexistente são recusadas.
        Assert.False(PermissionCatalog.IsAllowed(OperationalScope.TENANT_ADMIN, "MEMBRO:EDITAR"));
        Assert.False(PermissionCatalog.IsAllowed(OperationalScope.SUPPLIER, "demanda:criar"));
        Assert.False(PermissionCatalog.IsAllowed(OperationalScope.TENANT_ADMIN, "usuario:editar"));
    }

    // ---------- Chaves de metadata da auditoria ----------

    [Fact]
    public void RT_8_Arquitetura_TodoTipoNovoDeAuditoriaTemAsChavesClassificadas()
    {
        // Os tipos novos são exatamente os que vêm depois dos 16 originais no enum; todos têm entrada na tabela.
        var all = Enum.GetValues<AuditEventType>();
        var afterOriginal = all.SkipWhile(t => t != AuditEventType.TEMP_PASSWORD_REISSUED).Skip(1).ToArray();
        Assert.Equal(NewAuditTypes.Order(), afterOriginal.Order());
        Assert.Equal(NewAuditTypes.Order(), AuditMetadataKeys.AllowedKeysByType.Keys.Order());
        var missing = afterOriginal.Where(t => !AuditMetadataKeys.AllowedKeysByType.ContainsKey(t)).ToList();
        Assert.True(missing.Count == 0, $"Tipo de auditoria sem chaves classificadas: {string.Join(", ", missing)}");

        // Toda chave é snake_case; as pessoais em uso estão na lista fechada (as demais são não pessoais por definição).
        var keys = AuditMetadataKeys.AllowedKeysByType.Values.SelectMany(k => k).Distinct().ToList();
        Assert.All(keys, k => Assert.Matches(new Regex("^[a-z][a-z_]*$"), k));
        Assert.All(keys.Where(k => k.Contains("email") || k.Contains("name") || k == "note"),
            k => Assert.True(AuditMetadataKeys.IsPersonal(k), $"Chave com cara de dado pessoal não classificada: {k}"));
    }

    [Fact]
    public void RT_8_ChavesPessoais_ListaFechadaIgualADaFuncaoDeAnonimizacao()
    {
        AssertSet(["email", "name", "old_email", "new_email", "old_name", "new_name", "note"], AuditMetadataKeys.PersonalKeys);

        // A função anonymize_user_audit remove exatamente a mesma lista.
        var migration = File.ReadAllText(FindRepoFile(
            "src/IdentityService/Modules/M11Esquema/Persistence/Migrations/20261212212541_AddUserManagement.cs"));
        var match = Regex.Match(migration, @"metadata - ARRAY\[(?<keys>[^\]]+)\]");
        Assert.True(match.Success);
        var functionKeys = Regex.Matches(match.Groups["keys"].Value, "'([a-z_]+)'").Select(m => m.Groups[1].Value);
        AssertSet(functionKeys, AuditMetadataKeys.PersonalKeys);
    }

    [Fact]
    public void RT_8_ChavesDosTiposRev2_SemDadoPessoal()
    {
        AssertSet(["sessions_count", "scope"], AuditMetadataKeys.AllowedKeysByType[AuditEventType.SESSIONS_LISTED]);
        AssertSet(["restored_status"], AuditMetadataKeys.AllowedKeysByType[AuditEventType.USER_RESTORED]);
        Assert.False(AuditMetadataKeys.IsPersonal("sessions_count"));
        Assert.False(AuditMetadataKeys.IsPersonal("scope"));
        Assert.False(AuditMetadataKeys.IsPersonal("restored_status"));

        // Os tipos que guardam dado pessoal são só os de troca de e-mail/nome; a anonimização limpa esses campos.
        var withPersonal = AuditMetadataKeys.AllowedKeysByType.Where(t => t.Value.Any(AuditMetadataKeys.IsPersonal)).Select(t => t.Key);
        Assert.Equal([AuditEventType.USER_UPDATED, AuditEventType.EMAIL_CHANGE_REQUESTED], withPersonal.Order());
        Assert.True(AuditMetadataKeys.IsAllowed(AuditEventType.USER_DELETED, "reason"));
        Assert.False(AuditMetadataKeys.IsAllowed(AuditEventType.USER_DELETED, "email"));
        Assert.False(AuditMetadataKeys.IsAllowed(AuditEventType.LOGIN_SUCCESS, "scope"));
    }

    private static void AssertSet(IEnumerable<string> expected, IEnumerable<string> actual) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IdentityService.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, relative);
    }
}

/// <summary>T-003: <c>ERR-CTX-009</c> sai pelo tratador global com o formato de erro atual (RFC 9457 + <c>code</c>).</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M00GestaoUsuariosErroProtecaoTests
{
    private readonly TestcontainersFixture _fixture;

    public M00GestaoUsuariosErroProtecaoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 60000)]
    public async Task RT_7_ErrCtx009_Responde409NoFormatoDeErroAtual()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Services.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01"));
        builder.Services.AddM00Transversal(builder.Configuration);

        await using var app = builder.Build();
        app.UseM00Transversal();
        app.MapPost("/teste-protecao", () => { throw new ApiErrorException("ERR-CTX-009"); });
        app.MapPost("/teste-conflito", () => { throw new ApiErrorException("ERR-CTX-005"); });
        await app.StartAsync();
        var client = app.GetTestClient();

        var protection = await PostAsync(client, "/teste-protecao");
        var conflict = await PostAsync(client, "/teste-conflito");

        Assert.Equal(HttpStatusCode.Conflict, protection.Status);
        Assert.Equal("application/problem+json", protection.ContentType);
        using var doc = JsonDocument.Parse(protection.Body);
        Assert.Equal("ERR-CTX-009", doc.RootElement.GetProperty("code").GetString());
        Assert.Equal(409, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Operação recusada por regra de proteção da conta ou do tenant", doc.RootElement.GetProperty("title").GetString());

        // Mesmo formato (mesmo conjunto de propriedades) de um 409 já existente.
        using var other = JsonDocument.Parse(conflict.Body);
        Assert.Equal(
            other.RootElement.EnumerateObject().Select(p => p.Name).Order(),
            doc.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(conflict.ContentType, protection.ContentType);

        await app.StopAsync();
    }

    private static async Task<(HttpStatusCode Status, string? ContentType, string Body)> PostAsync(HttpClient client, string path)
    {
        var res = await client.PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"));
        return (res.StatusCode, res.Content.Headers.ContentType?.MediaType, await res.Content.ReadAsStringAsync());
    }
}
