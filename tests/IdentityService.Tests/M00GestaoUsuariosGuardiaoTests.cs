using System.Net;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Middleware;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Regras de autorização (ADR-27 §2.2): só PLATFORM_ADMIN ou titular, com 403 no formato de erro.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M00GestaoUsuariosGuardiaoTests(TestcontainersFixture fixture)
{
    private static readonly Guid Self = Guid.Parse("01900000-0000-7000-8000-0000000000c1");
    private static readonly Guid Other = Guid.Parse("01900000-0000-7000-8000-0000000000c2");

    private static AuthContext PlatformAdmin() => new() { UserId = Self, PlatformRole = PlatformRole.PLATFORM_ADMIN };

    private static AuthContext CommonUser() => new() { UserId = Self, PlatformRole = PlatformRole.NONE };

    /// <summary>Conta do ator com este papel e uma sessão ativa no banco, que é onde o filtro confere.</summary>
    private async Task<Guid> SeedSelfAsync(PlatformRole role)
    {
        await fixture.CleanDatabaseAsync();
        await using var db = fixture.CreateDbContext();
        db.UserAccounts.Add(new UserAccount { Id = Self, Email = "ator@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Ator", PlatformRole = role, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return fixture.OpenSession(Self);
    }

    private static string? Outcome(Action action)
    {
        try { action(); return null; }
        catch (ApiErrorException ex) { return ex.Code; }
    }

    [Fact]
    public void RT_1_Matriz_SoPlatformAdmin()
    {
        Assert.Null(Outcome(() => WriteGuard.RequirePlatformAdmin(PlatformRole.PLATFORM_ADMIN)));
        Assert.Equal("ERR-CTX-007", Outcome(() => WriteGuard.RequirePlatformAdmin(PlatformRole.NONE)));
    }

    [Theory]
    [InlineData(false, PlatformRole.PLATFORM_ADMIN, "ERR-AUTH-002")]
    [InlineData(false, null, "ERR-AUTH-002")]
    [InlineData(true, PlatformRole.NONE, "ERR-CTX-007")]
    [InlineData(true, PlatformRole.PLATFORM_ADMIN, null)]
    public async Task T004_FiltroDeAdministracao_SemToken401_SemPapel403(bool authenticated, PlatformRole? role, string? expected)
    {
        var auth = new AuthContext { IsAuthenticated = authenticated, PlatformRole = role };
        if (authenticated) (auth.UserId, auth.FamilyId) = (Self, await SeedSelfAsync(role!.Value));
        await using var services = new ServiceCollection().AddSingleton<IAuthContext>(auth).AddSingleton(TimeProvider.System)
            .AddScoped(_ => fixture.CreateDbContext()).BuildServiceProvider();
        var context = EndpointFilterInvocationContext.Create(new DefaultHttpContext { RequestServices = services });
        var reached = false;

        string? code = null;
        try
        {
            await new RequirePlatformAdmin().InvokeAsync(context, _ => { reached = true; return ValueTask.FromResult<object?>(null); });
        }
        catch (ApiErrorException ex) { code = ex.Code; }

        Assert.Equal(expected, code);
        Assert.Equal(expected is null, reached);
    }

    [Theory]
    [InlineData("EP-33, EP-34, EP-40 a EP-42", true)]
    [InlineData("EP-35", false)]
    [InlineData("EP-45", true)]
    [InlineData("EP-46", false)]
    public void RT_1_Matriz_Titular(string routes, bool allowPlatformAdmin)
    {
        _ = routes;
        string? Run(IAuthContext auth, Guid target) =>
            Outcome(() => WriteGuard.RequireSelf(auth, target, allowPlatformAdmin));

        Assert.Null(Run(CommonUser(), Self));
        Assert.True(WriteGuard.RequireSelf(CommonUser(), Self, allowPlatformAdmin));
        Assert.Equal("ERR-CTX-007", Run(CommonUser(), Other));
        Assert.Equal(allowPlatformAdmin ? null : "ERR-CTX-007", Run(PlatformAdmin(), Other));
    }

    [Fact(Timeout = 60000)]
    public async Task RT_3_RotaDeTeste_UsaOGrupoEOGuardiaoEResponde403NoFormatoDeErro()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddScoped<IAuthContext, AuthContext>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped(_ => fixture.CreateDbContext());

        AuthContext current = CommonUser();
        var family = await SeedSelfAsync(PlatformRole.NONE);
        await using var app = builder.Build();
        app.UseMiddleware<GlobalExceptionHandlerMiddleware>();
        app.Use((ctx, next) =>
        {
            // No lugar do AuthContextMiddleware: copia a identidade do teste para o contexto da requisição.
            var auth = (AuthContext)ctx.RequestServices.GetRequiredService<IAuthContext>();
            auth.IsAuthenticated = true;
            auth.UserId = current.UserId;
            auth.FamilyId = family;
            auth.PlatformRole = current.PlatformRole;
            return next(ctx);
        });
        // As rotas só usam o grupo ou o guardião; nenhuma regra própria.
        app.MapGet("/teste/{userId:guid}", (Guid userId, IAuthContext auth) =>
        {
            WriteGuard.RequireSelf(auth, userId, allowPlatformAdmin: false);
            return Results.Ok();
        });
        app.MapAdministration().MapDelete("/teste/{userId:guid}", (Guid userId) => Results.NoContent());
        await app.StartAsync();
        var client = app.GetTestClient();

        async Task<(HttpStatusCode Status, string? Code)> Call(HttpMethod method, Guid user)
        {
            var res = await client.SendAsync(new HttpRequestMessage(method, $"/teste/{user}"));
            var body = await res.Content.ReadAsStringAsync();
            string? code = null;
            if (res.Content.Headers.ContentType?.MediaType == "application/problem+json")
                code = JsonDocument.Parse(body).RootElement.GetProperty("code").GetString();
            return (res.StatusCode, code);
        }

        Assert.Equal((HttpStatusCode.OK, null), await Call(HttpMethod.Get, Self));
        Assert.Equal((HttpStatusCode.Forbidden, "ERR-CTX-007"), await Call(HttpMethod.Get, Other));
        Assert.Equal((HttpStatusCode.Forbidden, "ERR-CTX-007"), await Call(HttpMethod.Delete, Self));

        current = PlatformAdmin();
        family = await SeedSelfAsync(PlatformRole.PLATFORM_ADMIN);
        Assert.Equal((HttpStatusCode.NoContent, null), await Call(HttpMethod.Delete, Other));
        Assert.Equal((HttpStatusCode.Forbidden, "ERR-CTX-007"), await Call(HttpMethod.Get, Other));

        await app.StopAsync();
    }
}
