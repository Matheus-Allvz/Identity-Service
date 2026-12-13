using System.Net;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Middleware;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IdentityService.Modules.M00Transversal.Auth.PermissionCatalog;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-011 (C14, TDD §4.8): guardião de escrita — <c>act</c> em escrita → 403, regra "admin no
/// tenant" (403 sem permissão, 404 fora de <c>allowed_tenants</c>), rotas só de PLATFORM_ADMIN e do titular, e a
/// anti-escalada só para papéis de escopo <c>TENANT_ADMIN</c>.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
public class M00GestaoUsuariosGuardiaoTests
{
    private static readonly Guid TenantA = Guid.Parse("01900000-0000-7000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("01900000-0000-7000-8000-00000000000b");
    private static readonly Guid Self = Guid.Parse("01900000-0000-7000-8000-0000000000c1");
    private static readonly Guid Other = Guid.Parse("01900000-0000-7000-8000-0000000000c2");

    // GROUP_MANAGER depois da AddUserManagement: as permissões que um TENANT_ADMIN carrega no token.
    private static readonly string[] GroupManager =
        [MapaVisualizar, MembroListar, MembroVincular, TenantCriar, TenantListar, UsuarioCriar, UsuarioSuspender,
         MembroEditar, MembroRemover, AuditoriaLer, PapelGerenciar];

    private static AuthContext PlatformAdmin(bool act = false) => new()
    {
        UserId = Self, PlatformRole = PlatformRole.PLATFORM_ADMIN, ActorUserId = act ? Other : null,
    };

    private static AuthContext TenantAdmin(string[]? permissions = null, bool act = false,
        OperationalScope scope = OperationalScope.TENANT_ADMIN) => new()
    {
        UserId = Self, PlatformRole = PlatformRole.NONE, ActiveScope = scope, ActiveTenantId = TenantA,
        AllowedTenants = [TenantA], Permissions = permissions ?? GroupManager, ActorUserId = act ? Other : null,
    };

    private static string? Outcome(Action action)
    {
        try { action(); return null; }
        catch (ApiErrorException ex) { return ex.Code; }
    }

    // ---------- Matriz §4.8: rotas "admin no tenant" ----------

    /// <summary>Linhas da matriz com coluna TENANT_ADMIN: (rotas, permissão, é escrita).</summary>
    public static TheoryData<string, string, bool> TenantAdminRoutes => new()
    {
        { "EP-26, EP-27", MembroListar, false },
        { "EP-28, EP-32", MembroEditar, true },
        { "EP-29", MembroRemover, true },
        { "EP-36", MembroListar, false },
        { "EP-37, EP-38", UsuarioSuspender, true },
        { "EP-39", AuditoriaLer, false },
        { "EP-40", MembroEditar, false },
        { "EP-41, EP-42", MembroEditar, true },
        { "EP-15 INVITE, EP-43", UsuarioCriar, true },
        { "EP-48 a EP-50", PapelGerenciar, true },
    };

    [Theory]
    [MemberData(nameof(TenantAdminRoutes))]
    public void RT_1_Matriz_AdminNoTenant(string routes, string permission, bool isWrite)
    {
        _ = routes;
        string? Run(IAuthContext auth, Guid tenant) =>
            Outcome(() => WriteGuard.RequireTenantAdmin(auth, tenant, permission, isWrite));

        // PLATFORM_ADMIN: sim, em qualquer tenant (inclusive fora de allowed_tenants).
        Assert.Null(Run(PlatformAdmin(), TenantA));
        Assert.Null(Run(PlatformAdmin(), TenantB));
        Assert.True(WriteGuard.RequireTenantAdmin(PlatformAdmin(), TenantB, permission, isWrite));

        // TENANT_ADMIN com a permissão, no próprio tenant: sim.
        Assert.Null(Run(TenantAdmin(), TenantA));
        Assert.False(WriteGuard.RequireTenantAdmin(TenantAdmin(), TenantA, permission, isWrite));

        // Sem a permissão da rota → 403 (antes de olhar o tenant: também 403 em outro tenant).
        var without = GroupManager.Where(p => p != permission).ToArray();
        Assert.Equal("ERR-CTX-007", Run(TenantAdmin(without), TenantA));
        Assert.Equal("ERR-CTX-007", Run(TenantAdmin(without), TenantB));

        // Com a permissão mas escopo ativo operacional → 403 (permissão sozinha não basta).
        Assert.Equal("ERR-CTX-007", Run(TenantAdmin(scope: OperationalScope.BUYER), TenantA));

        // Usuário comum (sem escopo ativo) → 403.
        Assert.Equal("ERR-CTX-007", Run(new AuthContext { UserId = Self, PlatformRole = PlatformRole.NONE, Permissions = GroupManager }, TenantA));

        // Com a permissão, tenant fora de allowed_tenants → 404 (AC-001.6, RT-2).
        Assert.Equal("ERR-CTX-008", Run(TenantAdmin(), TenantB));

        // act: escrita → 403 para todos (RT-3); leitura aceita act.
        if (isWrite)
        {
            Assert.Equal("ERR-CTX-007", Run(PlatformAdmin(act: true), TenantA));
            Assert.Equal("ERR-CTX-007", Run(TenantAdmin(act: true), TenantA));
            Assert.Equal("ERR-CTX-007", Run(TenantAdmin(act: true), TenantB)); // act vem antes do 404
        }
        else
        {
            Assert.Null(Run(PlatformAdmin(act: true), TenantA));
            Assert.Null(Run(TenantAdmin(act: true), TenantA));
        }
    }

    [Theory]
    [InlineData("membro:LISTAR")]
    [InlineData(" membro:listar")]
    public void RT_1_PermissaoComparadaExata(string tokenPermission)
    {
        Assert.Equal("ERR-CTX-007", Outcome(() =>
            WriteGuard.RequireTenantAdmin(TenantAdmin([tokenPermission]), TenantA, MembroListar, false)));
    }

    // ---------- Matriz §4.8: só PLATFORM_ADMIN (EP-30, EP-31, EP-47) ----------

    [Fact]
    public void RT_1_Matriz_SoPlatformAdmin()
    {
        Assert.Null(Outcome(() => WriteGuard.RequirePlatformAdmin(PlatformAdmin(), isWrite: true)));
        Assert.Equal("ERR-CTX-007", Outcome(() => WriteGuard.RequirePlatformAdmin(TenantAdmin(), isWrite: true)));
        Assert.Equal("ERR-CTX-007", Outcome(() => WriteGuard.RequirePlatformAdmin(PlatformAdmin(act: true), isWrite: true)));
        Assert.Equal("ERR-CTX-007", Outcome(() => WriteGuard.RequirePlatformAdmin(
            new AuthContext { UserId = Self, PlatformRole = PlatformRole.SUPPORT_AGENT }, isWrite: true)));
    }

    // ---------- Matriz §4.8: titular ----------

    [Theory]
    [InlineData("EP-33, EP-34", true, true)]
    [InlineData("EP-35", false, true)]
    [InlineData("EP-45", true, false)]
    [InlineData("EP-46", false, true)]
    public void RT_1_Matriz_Titular(string routes, bool allowPlatformAdmin, bool isWrite)
    {
        _ = routes;
        string? Run(IAuthContext auth, Guid target) =>
            Outcome(() => WriteGuard.RequireSelf(auth, target, allowPlatformAdmin, isWrite));

        Assert.Null(Run(TenantAdmin(), Self));
        Assert.True(WriteGuard.RequireSelf(TenantAdmin(), Self, allowPlatformAdmin, isWrite));
        Assert.Equal("ERR-CTX-007", Run(TenantAdmin(), Other)); // TENANT_ADMIN não age por outro titular
        Assert.Equal(allowPlatformAdmin ? null : "ERR-CTX-007", Run(PlatformAdmin(), Other));

        if (isWrite)
            Assert.Equal("ERR-CTX-007", Run(TenantAdmin(act: true), Self));
        else
            Assert.Null(Run(TenantAdmin(act: true), Self));
    }

    // ---------- Anti-escalada (§4.8, AC-003.10, AC-013.3) ----------

    private static (OperationalScope, IReadOnlyCollection<string>) R(OperationalScope scope, params string[] permissions) =>
        (scope, permissions);

    [Fact]
    public void AC_003_10_PapelAdministrativoComPermissaoAMais_Da403()
    {
        // TENANT_ADMIN sem papel:gerenciar no token tenta atribuir papel administrativo que tem papel:gerenciar.
        var auth = TenantAdmin(GroupManager.Where(p => p != PapelGerenciar).ToArray());
        Assert.Equal("ERR-CTX-007", Outcome(() => WriteGuard.EnsureNoAdminEscalation(auth,
            [R(OperationalScope.TENANT_ADMIN, MembroListar, PapelGerenciar)])));
        // Um papel bom e um ruim na mesma troca → 403.
        Assert.Equal("ERR-CTX-007", Outcome(() => WriteGuard.EnsureNoAdminEscalation(auth,
            [R(OperationalScope.BUYER, DemandaCriar), R(OperationalScope.TENANT_ADMIN, PapelGerenciar)])));
    }

    [Fact]
    public void AC_003_10_PapelAdministrativoContidoNoToken_EhLiberado()
    {
        Assert.Null(Outcome(() => WriteGuard.EnsureNoAdminEscalation(TenantAdmin(),
            [R(OperationalScope.TENANT_ADMIN, GroupManager)])));
        Assert.Null(Outcome(() => WriteGuard.EnsureNoAdminEscalation(TenantAdmin(),
            [R(OperationalScope.TENANT_ADMIN, MembroListar)])));
        Assert.Null(Outcome(() => WriteGuard.EnsureNoAdminEscalation(TenantAdmin(),
            [R(OperationalScope.TENANT_ADMIN)])));
    }

    [Fact]
    public void AC_003_10_PapelOperacional_EhLiberadoMesmoSemAsPermissoesNoToken()
    {
        // O token do TENANT_ADMIN só tem permissões administrativas; os operacionais seguem liberados como no EP-07.
        Assert.Null(Outcome(() => WriteGuard.EnsureNoAdminEscalation(TenantAdmin(),
        [
            R(OperationalScope.BUYER, DemandaCriar, DemandaListar, LeilaoParticipar, PedidoVisualizar),
            R(OperationalScope.SUPPLIER, EstoqueAtualizar, FornecimentoPublicar),
            R(OperationalScope.CARRIER, FreteCotar),
        ])));
    }

    [Fact]
    public void AC_013_3_PlatformAdmin_NaoTemTravaDeEscalada()
    {
        Assert.Null(Outcome(() => WriteGuard.EnsureNoAdminEscalation(PlatformAdmin(),
            [R(OperationalScope.TENANT_ADMIN, GroupManager)])));
    }

    // ---------- Rota de teste sem lógica própria ----------

    [Fact(Timeout = 60000)]
    public async Task RT_3_RotaDeTeste_UsaOGuardiaoEResponde403E404NoFormatoDeErro()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddScoped<IAuthContext, AuthContext>();

        AuthContext current = TenantAdmin();
        await using var app = builder.Build();
        app.UseMiddleware<GlobalExceptionHandlerMiddleware>();
        app.Use((ctx, next) =>
        {
            // No lugar do AuthContextMiddleware: copia a identidade do teste para o contexto da requisição.
            var auth = (AuthContext)ctx.RequestServices.GetRequiredService<IAuthContext>();
            auth.UserId = current.UserId;
            auth.PlatformRole = current.PlatformRole;
            auth.ActiveScope = current.ActiveScope;
            auth.AllowedTenants = current.AllowedTenants;
            auth.Permissions = current.Permissions;
            auth.ActorUserId = current.ActorUserId;
            return next(ctx);
        });
        // As rotas só chamam o guardião; nenhuma regra própria.
        app.MapGet("/teste/tenants/{tenantId:guid}/members", (Guid tenantId, IAuthContext auth) =>
        {
            WriteGuard.RequireTenantAdmin(auth, tenantId, MembroListar, isWrite: false);
            return Results.Ok();
        });
        app.MapDelete("/teste/tenants/{tenantId:guid}/members", (Guid tenantId, IAuthContext auth) =>
        {
            WriteGuard.RequireTenantAdmin(auth, tenantId, MembroRemover, isWrite: true);
            return Results.NoContent();
        });
        await app.StartAsync();
        var client = app.GetTestClient();

        async Task<(HttpStatusCode Status, string? Code)> Call(HttpMethod method, Guid tenant)
        {
            var res = await client.SendAsync(new HttpRequestMessage(method, $"/teste/tenants/{tenant}/members"));
            var body = await res.Content.ReadAsStringAsync();
            string? code = null;
            if (res.Content.Headers.ContentType?.MediaType == "application/problem+json")
                code = JsonDocument.Parse(body).RootElement.GetProperty("code").GetString();
            return (res.StatusCode, code);
        }

        current = TenantAdmin();
        Assert.Equal((HttpStatusCode.OK, null), await Call(HttpMethod.Get, TenantA));
        Assert.Equal((HttpStatusCode.NoContent, null), await Call(HttpMethod.Delete, TenantA));
        Assert.Equal((HttpStatusCode.NotFound, "ERR-CTX-008"), await Call(HttpMethod.Get, TenantB));
        Assert.Equal((HttpStatusCode.NotFound, "ERR-CTX-008"), await Call(HttpMethod.Delete, TenantB));

        current = TenantAdmin([MembroListar]);
        Assert.Equal((HttpStatusCode.OK, null), await Call(HttpMethod.Get, TenantA));
        Assert.Equal((HttpStatusCode.Forbidden, "ERR-CTX-007"), await Call(HttpMethod.Delete, TenantA));

        current = TenantAdmin(act: true);
        Assert.Equal((HttpStatusCode.OK, null), await Call(HttpMethod.Get, TenantA));
        Assert.Equal((HttpStatusCode.Forbidden, "ERR-CTX-007"), await Call(HttpMethod.Delete, TenantA));

        current = PlatformAdmin();
        Assert.Equal((HttpStatusCode.NoContent, null), await Call(HttpMethod.Delete, TenantB));

        current = PlatformAdmin(act: true);
        Assert.Equal((HttpStatusCode.Forbidden, "ERR-CTX-007"), await Call(HttpMethod.Delete, TenantB));

        await app.StopAsync();
    }
}
