using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Feature 007 (T-008): quem entra em cada projeto (EP-53) e os projetos da pessoa (EP-51).</summary>
[Collection("SharedContainers")]
public class M05AcessosTests(TestcontainersFixture fixture)
{
    private const string Projects = "/api/v1/projects";
    private const string Mine = "/api/v1/auth/me/projects";
    private const string Password = "Senha#Acessos-2026";
    private static readonly string PasswordHash = new PasswordHasher().HashPassword(Password);

    private const string AccessState = "SELECT coalesce(string_agg(role, ','), '') FROM project_access";

    private const string AccessEvents =
        "SELECT coalesce(string_agg(event_type || ' ' || (metadata->>'role'), ',' ORDER BY id), '') FROM auth_audit_log WHERE event_type LIKE 'PROJECT_ACCESS%'";

    private WebApplicationFactory<Program> CreateFactory(Func<string, Task>? beforeRead = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01"));
                if (beforeRead is not null)
                    s.ConfigureDbContext<IdentityDbContext>(o => o.AddInterceptors(new BeforeRead(beforeRead)));
            });
        });

    // ---------- EP-53 ----------

    [Fact(Timeout = 120000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_3_administrador_libera_muda_papel_lista_e_remove()
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var project = await ProjectAsync(admin.Client, "planner");
        var bruno = await SeedAsync("Bruno", "bruno@example.test");
        var ana2 = await SeedAsync("Ana", "ana2@example.test");
        var ana1 = await SeedAsync("Ana", "ana1@example.test");

        var granted = await PutAsync(admin.Client, project, bruno, "USER");
        Assert.Equal(HttpStatusCode.OK, granted.Status);
        Assert.True(granted.NoStore);
        Assert.Equal(["user", "role", "created_at"], Keys(granted.Body));
        Assert.Equal(["id", "email", "name", "status"], Keys(granted.Body.GetProperty("user")));
        Assert.Equal((bruno.ToString("D"), "bruno@example.test", "Bruno", "ACTIVE", "USER"), Fields(granted.Body));

        // Repetir não muda nada; mudar o papel mantém a data da liberação.
        await ScalarAsync("UPDATE project_access SET created_at = '2026-01-02T03:04:05Z'");
        foreach (var role in new[] { "USER", "ADMIN" })
        {
            var again = await PutAsync(admin.Client, project, bruno, role);
            Assert.Equal(HttpStatusCode.OK, again.Status);
            Assert.Equal((role, "2026-01-02T03:04:05Z"), (again.Body.GetProperty("role").GetString(), again.Body.GetProperty("created_at").GetString()));
        }

        await PutAsync(admin.Client, project, ana2, "USER");
        await PutAsync(admin.Client, project, ana1, "USER");
        await PutAsync(admin.Client, await ProjectAsync(admin.Client, "outro"), await SeedAsync("De fora", "fora@example.test"), "USER");

        var list = await SendAsync(admin.Client, HttpMethod.Get, $"{Projects}/{project}/access");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.True(list.NoStore);
        Assert.Equal(["user", "role", "created_at"], Keys(list.Body[0]));
        Assert.Equal(
            [(ana1.ToString("D"), "ana1@example.test", "Ana", "ACTIVE", "USER"), (ana2.ToString("D"), "ana2@example.test", "Ana", "ACTIVE", "USER"),
                (bruno.ToString("D"), "bruno@example.test", "Bruno", "ACTIVE", "ADMIN")],
            list.Body.EnumerateArray().Select(Fields));

        // Remover é idempotente.
        for (var i = 0; i < 2; i++)
        {
            var removed = await SendAsync(admin.Client, HttpMethod.Delete, $"{Projects}/{project}/access/{bruno}");
            Assert.Equal((HttpStatusCode.NoContent, true), (removed.Status, removed.NoStore));
        }

        Assert.Equal(2, (await SendAsync(admin.Client, HttpMethod.Get, $"{Projects}/{project}/access")).Body.GetArrayLength());
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_3_lista_nao_le_o_hash_da_senha()
    {
        var reads = new List<string>();
        await using var factory = CreateFactory(sql => { reads.Add(sql); return Task.CompletedTask; });
        var admin = await AdminAsync(factory);
        var project = await ProjectAsync(admin.Client, "planner");
        await PutAsync(admin.Client, project, await SeedAsync("Bruno", "bruno@example.test"), "USER");
        reads.Clear();

        Assert.Equal(1, (await SendAsync(admin.Client, HttpMethod.Get, $"{Projects}/{project}/access")).Body.GetArrayLength());

        Assert.Contains(reads, sql => sql.Contains("FROM project_access"));
        Assert.DoesNotContain(reads, sql => sql.Contains("password_hash"));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_6_acesso_audita_ator_conta_e_projeto_so_quando_muda()
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var project = await ProjectAsync(admin.Client, "planner");
        var user = await SeedAsync("Bruno", "bruno@example.test");
        var path = $"{Projects}/{project}/access/{user}";

        await SendAsync(admin.Client, HttpMethod.Delete, path);
        foreach (var role in new[] { "USER", "USER", "ADMIN", "ADMIN" }) await PutAsync(admin.Client, project, user, role);
        await SendAsync(admin.Client, HttpMethod.Delete, path);
        await SendAsync(admin.Client, HttpMethod.Delete, path);

        var who = $"{admin.Id} {user} {project}";
        Assert.Equal(string.Join('\n',
            $$"""PROJECT_ACCESS_GRANTED {{who}} {"role": "USER"}""",
            $$"""PROJECT_ACCESS_ROLE_CHANGED {{who}} {"role": "ADMIN"}""",
            $$"""PROJECT_ACCESS_REMOVED {{who}} {"role": "ADMIN"}"""),
            await ScalarAsync("SELECT string_agg(event_type || ' ' || actor_user_id || ' ' || user_id || ' ' || project_id || ' ' || metadata::text, E'\\n' ORDER BY id) " +
                              "FROM auth_audit_log WHERE event_type LIKE 'PROJECT_ACCESS%'"));
        Assert.Equal("", await ScalarAsync(AccessState));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_6_sem_auditoria_o_acesso_nao_muda()
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var project = await ProjectAsync(admin.Client, "planner");
        var with = await SeedAsync("Com acesso", "com@example.test");
        var without = await SeedAsync("Sem acesso", "sem@example.test");
        await PutAsync(admin.Client, project, with, "USER");

        await ScalarAsync("ALTER TABLE auth_audit_log ADD CONSTRAINT ck_teste_sem_auditoria CHECK (event_type NOT LIKE 'PROJECT_ACCESS%') NOT VALID");
        try
        {
            Assert.Equal(HttpStatusCode.InternalServerError, (await PutAsync(admin.Client, project, without, "USER")).Status);
            Assert.Equal(HttpStatusCode.InternalServerError, (await PutAsync(admin.Client, project, with, "ADMIN")).Status);
            Assert.Equal(HttpStatusCode.InternalServerError,
                (await SendAsync(admin.Client, HttpMethod.Delete, $"{Projects}/{project}/access/{with}")).Status);
            Assert.Equal(HttpStatusCode.InternalServerError, (await SendAsync(admin.Client, HttpMethod.Delete, $"/api/v1/users/{with}")).Status);
            Assert.Equal("USER", await ScalarAsync(AccessState));
        }
        finally
        {
            await ScalarAsync("ALTER TABLE auth_audit_log DROP CONSTRAINT ck_teste_sem_auditoria");
        }
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_3_pedido_invalido_da_400_e_alvo_desconhecido_ou_excluido_da_404()
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var project = await ProjectAsync(admin.Client, "planner");
        var user = await SeedAsync("Bruno", "bruno@example.test");
        var deleted = await SeedAsync("Excluída", "excluida@example.test");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin.Client, HttpMethod.Delete, $"/api/v1/users/{deleted}")).Status);
        const string ok = """{"role":"USER"}""";

        foreach (var json in new[] { """{"role":"OWNER"}""", """{"role":"user"}""", """{"role":"0"}""", """{"role":1}""", """{"role":null}""", "{}", "", """{"role":"USER","x":1}""" })
            await AssertProblemAsync(HttpMethod.Put, $"{project}/access/{user}", json, HttpStatusCode.BadRequest, "ERR-VAL-001");

        foreach (var (method, json) in new[] { (HttpMethod.Put, (string?)ok), (HttpMethod.Delete, null) })
        {
            await AssertProblemAsync(method, $"abc/access/{user}", json, HttpStatusCode.BadRequest, "ERR-VAL-001");
            await AssertProblemAsync(method, $"{project}/access/abc", json, HttpStatusCode.BadRequest, "ERR-VAL-001");
            await AssertProblemAsync(method, $"{Guid.NewGuid()}/access/{user}", json, HttpStatusCode.NotFound, "ERR-CTX-008");
            await AssertProblemAsync(method, $"{project}/access/{Guid.NewGuid()}", json, HttpStatusCode.NotFound, "ERR-CTX-008");
            await AssertProblemAsync(method, $"{project}/access/{deleted}", json, HttpStatusCode.NotFound, "ERR-CTX-008");
        }

        await AssertProblemAsync(HttpMethod.Get, "abc/access", null, HttpStatusCode.BadRequest, "ERR-VAL-001");
        await AssertProblemAsync(HttpMethod.Get, $"{Guid.NewGuid()}/access", null, HttpStatusCode.NotFound, "ERR-CTX-008");
        Assert.Equal(("", ""), (await ScalarAsync(AccessState), await ScalarAsync(AccessEvents)));

        async Task AssertProblemAsync(HttpMethod method, string path, string? json, HttpStatusCode status, string code)
        {
            var response = await SendAsync(admin.Client, method, $"{Projects}/{path}", json);
            Assert.True((status, code) == (response.Status, response.Code), $"{method} {path} {json}: {response.Status} {response.Code}");
        }
    }

    /// <summary>
    /// Ordem forçada: o teste segura a conta até o primeiro pedido parar em uma trava, depois o segundo, e só então solta.
    /// O <c>FOR UPDATE</c> também para quem não trava a conta, na chave estrangeira.
    /// </summary>
    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("", "PUT USER", "PUT USER", "200,200", "USER", "PROJECT_ACCESS_GRANTED USER")]
    [InlineData("", "PUT USER", "PUT ADMIN", "200,200", "ADMIN", "PROJECT_ACCESS_GRANTED USER,PROJECT_ACCESS_ROLE_CHANGED ADMIN")]
    [InlineData("USER", "PUT ADMIN", "PUT ADMIN", "200,200", "ADMIN", "PROJECT_ACCESS_ROLE_CHANGED ADMIN")]
    [InlineData("USER", "PUT ADMIN", "DELETE", "200,204", "", "PROJECT_ACCESS_ROLE_CHANGED ADMIN,PROJECT_ACCESS_REMOVED ADMIN")]
    [InlineData("USER", "DELETE", "PUT ADMIN", "204,200", "ADMIN", "PROJECT_ACCESS_REMOVED USER,PROJECT_ACCESS_GRANTED ADMIN")]
    [InlineData("USER", "DELETE", "DELETE", "204,204", "", "PROJECT_ACCESS_REMOVED USER")]
    [InlineData("", "PUT USER", "EXCLUIR", "200,204", "", "PROJECT_ACCESS_GRANTED USER,PROJECT_ACCESS_REMOVED USER")]
    [InlineData("", "EXCLUIR", "PUT USER", "204,404", "", "")]
    public async Task AC_005_6_pedidos_simultaneos_entram_em_fila(
        string before, string first, string second, string statuses, string after, string events)
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var project = await ProjectAsync(admin.Client, "planner");
        var user = await SeedAsync("Bruno", "bruno@example.test");
        if (before.Length > 0)
        {
            await PutAsync(admin.Client, project, user, before);
            await ScalarAsync("DELETE FROM auth_audit_log");
        }

        Task<Response> Start(string action) => Task.Run(() => action switch
        {
            "EXCLUIR" => SendAsync(admin.Client, HttpMethod.Delete, $"/api/v1/users/{user}"),
            "DELETE" => SendAsync(admin.Client, HttpMethod.Delete, $"{Projects}/{project}/access/{user}"),
            _ => PutAsync(admin.Client, project, user, action["PUT ".Length..])
        });

        await using var holder = new NpgsqlConnection(fixture.GetConnectionString());
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"SELECT id FROM user_account WHERE id = '{user}' FOR UPDATE", holder, tx))
            await cmd.ExecuteNonQueryAsync();

        var pending = new List<Task<Response>>();
        foreach (var action in new[] { first, second })
        {
            pending.Add(Start(action));
            for (var i = 0; await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") != $"{pending.Count}"; i++)
            {
                Assert.True(i < 500 && !pending.Any(p => p.IsCompleted), $"{action} não esperou a trava da conta");
                await Task.Delay(20);
            }
        }

        await tx.CommitAsync();

        var responses = await Task.WhenAll(pending);
        Assert.Equal(statuses, string.Join(',', responses.Select(r => (int)r.Status)));
        Assert.Equal((after, events), (await ScalarAsync(AccessState), await ScalarAsync(AccessEvents)));
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC_005_3_conta_excluida_perde_os_acessos_e_restaurar_nao_devolve(bool anonymize)
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var user = await SeedAsync("Bruno", "bruno@example.test");
        var other = await SeedAsync("Outra", "outra@example.test");
        var first = await ProjectAsync(admin.Client, "planner");
        var second = await ProjectAsync(admin.Client, "grafana");
        await PutAsync(admin.Client, first, user, "USER");
        await PutAsync(admin.Client, second, user, "ADMIN");
        await PutAsync(admin.Client, first, other, "USER");

        var gone = anonymize
            ? await SendAsync(admin.Client, HttpMethod.Post, $"/api/v1/users/{user}/anonymize", "{}")
            : await SendAsync(admin.Client, HttpMethod.Delete, $"/api/v1/users/{user}");
        Assert.Equal(HttpStatusCode.NoContent, gone.Status);

        // Um evento por projeto, com quem excluiu; o acesso dos outros fica.
        Assert.Equal(string.Join(',', new[] { $"{admin.Id} {first} USER", $"{admin.Id} {second} ADMIN" }.Order(StringComparer.Ordinal)),
            await ScalarAsync("SELECT string_agg(actor_user_id || ' ' || project_id || ' ' || (metadata->>'role'), ',' ORDER BY project_id::text COLLATE \"C\") " +
                              $"FROM auth_audit_log WHERE event_type = 'PROJECT_ACCESS_REMOVED' AND user_id = '{user}'"));
        Assert.Equal(other.ToString("D"), await ScalarAsync("SELECT string_agg(user_id::text, ',') FROM project_access"));

        if (!anonymize)
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin.Client, HttpMethod.Post, $"/api/v1/users/{user}/restore")).Status);
            Assert.Equal("ACTIVE", await ScalarAsync($"SELECT status FROM user_account WHERE id = '{user}'"));
            Assert.Equal(other.ToString("D"), await ScalarAsync("SELECT string_agg(user_id::text, ',') FROM project_access"));
        }
    }

    // ---------- EP-51 ----------

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_003_1_pessoa_ve_so_os_projetos_ativos_liberados()
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var user = await SeedAsync("Bruno", "bruno@example.test");
        var other = await SeedAsync("Outra", "outra@example.test");
        var client = await LoginAsync(factory, "bruno@example.test");

        var empty = await SendAsync(client, HttpMethod.Get, Mine);
        Assert.Equal(HttpStatusCode.OK, empty.Status);
        Assert.True(empty.NoStore);
        Assert.Equal(["user", "projects"], Keys(empty.Body));
        Assert.Equal(["id", "email", "name", "platform_role"], Keys(empty.Body.GetProperty("user")));
        Assert.Equal($$"""{"id":"{{user}}","email":"bruno@example.test","name":"Bruno","platform_role":"NONE"}""", empty.Body.GetProperty("user").GetRawText());
        Assert.Equal(0, empty.Body.GetProperty("projects").GetArrayLength());

        // Criados fora de ordem: a lista sai por sort_order e nome.
        await PutAsync(admin.Client, await ProjectAsync(admin.Client, "zeta", "Zeta", 1), user, "USER");
        await PutAsync(admin.Client, await ProjectAsync(admin.Client, "abc", "Beta", 1), user, "ADMIN");
        await PutAsync(admin.Client, await ProjectAsync(admin.Client, "primeiro", "Último nome", 0), user, "USER");
        await PutAsync(admin.Client, await ProjectAsync(admin.Client, "alheio"), other, "ADMIN");
        var suspended = await ProjectAsync(admin.Client, "suspenso", "Suspenso", 9);
        await SetProjectStatusAsync(admin.Client, suspended, "SUSPENDED");
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(admin.Client, suspended, user, "USER")).Status);

        var mine = (await SendAsync(client, HttpMethod.Get, Mine)).Body.GetProperty("projects");
        Assert.Equal("""{"slug":"primeiro","name":"Último nome","url":"https://primeiro.example.test","icon":"cal","role":"USER"}""", mine[0].GetRawText());
        Assert.Equal("primeiro:USER,abc:ADMIN,zeta:USER", await MineAsync(client));

        await SetProjectStatusAsync(admin.Client, suspended, "ACTIVE");
        Assert.Equal("primeiro:USER,abc:ADMIN,zeta:USER,suspenso:USER", await MineAsync(client));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_003_1_administrador_recebe_todos_os_ativos_e_o_papel_vem_do_banco()
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var user = await SeedAsync("Bruno", "bruno@example.test");
        var client = await LoginAsync(factory, "bruno@example.test");
        var planner = await ProjectAsync(admin.Client, "planner");
        await ProjectAsync(admin.Client, "grafana", "Zabumba", 5);
        await SetProjectStatusAsync(admin.Client, await ProjectAsync(admin.Client, "suspenso"), "SUSPENDED");
        await PutAsync(admin.Client, planner, admin.Id, "USER");
        await PutAsync(admin.Client, planner, user, "USER");

        Assert.Equal("planner:ADMIN,grafana:ADMIN", await MineAsync(admin.Client));
        Assert.Equal("planner:USER", await MineAsync(client));

        // Os dois tokens continuam os mesmos; só o papel no banco mudou.
        await ScalarAsync("UPDATE user_account SET platform_role = CASE platform_role WHEN 'NONE' THEN 'PLATFORM_ADMIN' ELSE 'NONE' END");
        Assert.Equal("planner:USER", await MineAsync(admin.Client));
        Assert.Equal("planner:ADMIN,grafana:ADMIN", await MineAsync(client));
        Assert.Equal("NONE", (await SendAsync(admin.Client, HttpMethod.Get, Mine)).Body.GetProperty("user").GetProperty("platform_role").GetString());
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_004_1_ep51_le_conta_e_projetos_do_mesmo_instante()
    {
        // Ordem forçada: entre a leitura da conta e a dos projetos, o administrador é rebaixado e nasce um projeto.
        var armed = false;
        await using var factory = CreateFactory(async sql =>
        {
            if (!armed || !sql.Contains("FROM project AS")) return;
            armed = false;
            await ScalarAsync("UPDATE user_account SET platform_role = 'NONE'; " +
                              "INSERT INTO project SELECT gen_random_uuid(), 'depois', 'Depois', url, icon, status, 9, created_at, updated_at FROM project");
        });
        var admin = await AdminAsync(factory);
        await ProjectAsync(admin.Client, "planner");

        armed = true;
        Assert.Equal("planner:ADMIN", await MineAsync(admin.Client));
        Assert.False(armed);
        Assert.Equal("planner,depois", await ScalarAsync("SELECT string_agg(slug, ',' ORDER BY sort_order) FROM project"));
        Assert.Equal("", await MineAsync(admin.Client));
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("remover acesso")]
    [InlineData("suspender projeto")]
    [InlineData("suspender conta")]
    [InlineData("revogar sessao")]
    public async Task AC_004_1_ep51_reflete_corte(string cut)
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var user = await SeedAsync("Bruno", "bruno@example.test");
        var project = await ProjectAsync(admin.Client, "planner");
        await PutAsync(admin.Client, project, user, "USER");
        var client = await LoginAsync(factory, "bruno@example.test");
        var sibling = await LoginAsync(factory, "bruno@example.test");
        Assert.Equal("planner:USER", await MineAsync(client));

        var (method, path, json) = cut switch
        {
            "remover acesso" => (HttpMethod.Delete, $"{Projects}/{project}/access/{user}", (string?)null),
            "suspender projeto" => (HttpMethod.Patch, $"{Projects}/{project}", """{"status":"SUSPENDED"}"""),
            "suspender conta" => (HttpMethod.Patch, $"/api/v1/users/{user}/status", """{"status":"SUSPENDED","reason":"Corte de teste"}"""),
            _ => (HttpMethod.Delete, $"/api/v1/users/{user}/sessions/{FamilyOf(client)}", null)
        };
        Assert.True((await SendAsync(admin.Client, method, path, json)).Status is HttpStatusCode.OK or HttpStatusCode.NoContent);

        // A resposta seguinte já reflete o corte, com o mesmo access token ainda válido.
        var next = await SendAsync(client, HttpMethod.Get, Mine);
        switch (cut)
        {
            case "suspender conta":
                // A denylist do Redis responde antes do banco, como em toda rota; o banco é provado no teste seguinte.
                Assert.Equal((HttpStatusCode.Forbidden, "ERR-AUTH-004"), (next.Status, next.Code));
                break;
            case "revogar sessao":
                Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-002"), (next.Status, next.Code));
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/api/v1/auth/me")).Status);
                Assert.Equal("planner:USER", await MineAsync(sibling));
                break;
            default:
                Assert.Equal(HttpStatusCode.OK, next.Status);
                Assert.Equal(0, next.Body.GetProperty("projects").GetArrayLength());
                break;
        }
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("UPDATE user_account SET status = 'LOCKED', locked_until = now() + interval '15 minutes' WHERE id = @u", true)]
    [InlineData("UPDATE user_account SET status = 'SUSPENDED' WHERE id = @u", false)]
    [InlineData("UPDATE user_account SET status = 'DELETED', deleted_at = now(), status_before_delete = 'ACTIVE' WHERE id = @u", false)]
    [InlineData("UPDATE refresh_token SET status = 'REVOKED', revoked_at = now() WHERE user_id = @u", false)]
    [InlineData("UPDATE refresh_token SET created_at = now() - interval '8 days', expires_at = now() - interval '1 second' WHERE user_id = @u", false)]
    public async Task AC_004_1_ep51_confere_conta_e_sessao_no_banco(string change, bool accepted)
    {
        await using var factory = CreateFactory();
        var admin = await AdminAsync(factory);
        var user = await SeedAsync("Bruno", "bruno@example.test");
        await PutAsync(admin.Client, await ProjectAsync(admin.Client, "planner"), user, "USER");
        var client = await LoginAsync(factory, "bruno@example.test");

        // Direto no banco: sem denylist, o token sozinho continua passando no middleware.
        await ScalarAsync(change.Replace("@u", $"'{user}'"));

        var response = await SendAsync(client, HttpMethod.Get, Mine);
        if (accepted)
        {
            Assert.Equal(HttpStatusCode.OK, response.Status);
            Assert.Equal("planner:USER", await MineAsync(client));
        }
        else
        {
            Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-002"), (response.Status, response.Code));
        }

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/api/v1/auth/me")).Status);
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_004_1_ep51_segue_a_familia_depois_do_refresh_e_recusa_familia_de_outra_pessoa()
    {
        await using var factory = CreateFactory();
        await AdminAsync(factory);
        var user = await SeedAsync("Bruno", "bruno@example.test");
        await SeedAsync("Outra", "outra@example.test");
        var other = await LoginAsync(factory, "outra@example.test");

        var login = await SendAsync(factory.CreateClient(), HttpMethod.Post, "/api/v1/auth/login",
            JsonSerializer.Serialize(new { email = "bruno@example.test", password = Password }));
        var client = WithToken(factory, login.Body.GetProperty("access_token").GetString()!);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(factory.CreateClient(), HttpMethod.Post, "/api/v1/auth/refresh",
            JsonSerializer.Serialize(new { refresh_token = login.Body.GetProperty("refresh_token").GetString() }))).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, Mine)).Status);

        // Família viva, mas de outra conta.
        var mixed = WithToken(factory, factory.Services.GetRequiredService<ITokenIssuer>()
            .Issue(new AccessTokenClaims(user, FamilyOf(other), PlatformRole.NONE)).AccessToken);
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-002"),
            await SendAsync(mixed, HttpMethod.Get, Mine) is var r ? (r.Status, r.Code) : default);
    }

    // ---------- Apoio ----------

    private sealed class BeforeRead(Func<string, Task> action) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await action(command.CommandText);
            return result;
        }
    }

    private static string[] Keys(JsonElement body) => body.EnumerateObject().Select(p => p.Name).ToArray();

    private static (string?, string?, string?, string?, string?) Fields(JsonElement access)
    {
        var user = access.GetProperty("user");
        return (user.GetProperty("id").GetString(), user.GetProperty("email").GetString(), user.GetProperty("name").GetString(),
            user.GetProperty("status").GetString(), access.GetProperty("role").GetString());
    }

    private static async Task<string> MineAsync(HttpClient client) =>
        string.Join(',', (await SendAsync(client, HttpMethod.Get, Mine)).Body.GetProperty("projects").EnumerateArray()
            .Select(p => $"{p.GetProperty("slug").GetString()}:{p.GetProperty("role").GetString()}"));

    private static Guid FamilyOf(HttpClient client)
    {
        var payload = client.DefaultRequestHeaders.Authorization!.Parameter!.Split('.')[1];
        using var doc = JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(payload));
        return doc.RootElement.GetProperty("fid").GetGuid();
    }

    private static Task<Response> PutAsync(HttpClient client, string project, Guid user, string role) =>
        SendAsync(client, HttpMethod.Put, $"{Projects}/{project}/access/{user}", $$"""{"role":"{{role}}"}""");

    private static async Task SetProjectStatusAsync(HttpClient client, string project, string status) =>
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, $"{Projects}/{project}", $$"""{"status":"{{status}}"}""")).Status);

    private static async Task<string> ProjectAsync(HttpClient client, string slug, string name = "Projeto", int order = 0)
    {
        var created = await SendAsync(client, HttpMethod.Post, Projects,
            $$"""{"slug":"{{slug}}","name":"{{name}}","url":"https://{{slug}}.example.test","icon":"cal","sort_order":{{order}}}""");
        Assert.Equal(HttpStatusCode.Created, created.Status);
        return created.Body.GetProperty("id").GetString()!;
    }

    private sealed record Response(HttpStatusCode Status, JsonElement Body, bool NoStore)
    {
        public string? Code => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("code", out var c) ? c.GetString() : null;
    }

    private static async Task<Response> SendAsync(HttpClient client, HttpMethod method, string path, string? json = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text.Length == 0 ? "null" : text);
        return new Response(response.StatusCode, doc.RootElement.Clone(), response.Headers.CacheControl?.NoStore == true);
    }

    private static HttpClient WithToken(WebApplicationFactory<Program> factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<HttpClient> LoginAsync(WebApplicationFactory<Program> factory, string email)
    {
        var login = await SendAsync(factory.CreateClient(), HttpMethod.Post, "/api/v1/auth/login", JsonSerializer.Serialize(new { email, password = Password }));
        Assert.Equal(HttpStatusCode.OK, login.Status);
        return WithToken(factory, login.Body.GetProperty("access_token").GetString()!);
    }

    private async Task<(HttpClient Client, Guid Id)> AdminAsync(WebApplicationFactory<Program> factory)
    {
        await fixture.CleanDatabaseAsync();
        var id = await SeedAsync("Admin", "admin@example.test", "PLATFORM_ADMIN");
        return (await LoginAsync(factory, "admin@example.test"), id);
    }

    private async Task<Guid> SeedAsync(string name, string email, string platformRole = "NONE")
    {
        var id = Guid.NewGuid();
        await ScalarAsync("INSERT INTO user_account (id, email, password_hash, name, status, platform_role, created_at, updated_at) VALUES " +
                          $"('{id}', '{email}', '{PasswordHash}', '{name}', 'ACTIVE', '{platformRole}', now(), now())");
        return id;
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }
}
