using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Feature 007 (T-007, EP-52): cadastro de projetos, só para PLATFORM_ADMIN.</summary>
[Collection("SharedContainers")]
public class M04ProjetosTests(TestcontainersFixture fixture)
{
    private const string Path = "/api/v1/projects";

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01")));
        });

    [Fact(Timeout = 120000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_1_administrador_cria_edita_suspende_e_reativa_projeto()
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);

        var created = await SendAsync(client, HttpMethod.Post, Path,
            """{"slug":"planner","name":" Planner ","url":"https://planner.example.test/app?a=1","icon":"cal","sort_order":2}""");
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = created.Body.GetProperty("id").GetString()!;
        Assert.Equal($"{Path}/{id}", created.Location);
        Assert.Equal(["id", "slug", "name", "url", "icon", "sort_order", "status", "created_at", "updated_at"],
            created.Body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("planner", "Planner", "https://planner.example.test/app?a=1", "cal", 2, "ACTIVE"), Fields(created.Body));

        // icon e sort_order são opcionais; a lista sai por sort_order e nome.
        foreach (var (slug, name, order) in new[] { ("zeta", "Zeta", 1), ("beta", "Beta", 2) })
        {
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(client, HttpMethod.Post, Path,
                $$"""{"slug":"{{slug}}","name":"{{name}}","url":"https://{{slug}}.example.test","sort_order":{{order}}}""")).Status);
        }

        var minimal = await SendAsync(client, HttpMethod.Post, Path, """{"slug":"minimo","name":"Mínimo","url":"https://m.example.test"}""");
        Assert.Equal(("", 0), (minimal.Body.GetProperty("icon").GetString(), minimal.Body.GetProperty("sort_order").GetInt32()));
        var list = await SendAsync(client, HttpMethod.Get, Path, null);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal(["minimo", "zeta", "beta", "planner"], list.Body.EnumerateArray().Select(p => p.GetProperty("slug").GetString()));

        var edited = await SendAsync(client, HttpMethod.Patch, $"{Path}/{id}",
            """{"name":"Agenda","url":"https://agenda.example.test","icon":"","sort_order":-1}""");
        Assert.Equal(HttpStatusCode.OK, edited.Status);
        Assert.Equal(("planner", "Agenda", "https://agenda.example.test", "", -1, "ACTIVE"), Fields(edited.Body));

        foreach (var status in new[] { "SUSPENDED", "ACTIVE" })
        {
            var changed = await SendAsync(client, HttpMethod.Patch, $"{Path}/{id}", $$"""{"status":"{{status}}"}""");
            Assert.Equal(HttpStatusCode.OK, changed.Status);
            Assert.Equal(("planner", "Agenda", "https://agenda.example.test", "", -1, status), Fields(changed.Body));
            var saved = (await SendAsync(client, HttpMethod.Get, Path, null)).Body.EnumerateArray()
                .Single(p => p.GetProperty("id").GetString() == id);
            Assert.Equal(status, saved.GetProperty("status").GetString());
        }
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_6_projeto_audita_ator_e_alvo()
    {
        await using var factory = CreateFactory();
        var (client, adminId) = await AdminAsync(factory);
        var created = await SendAsync(client, HttpMethod.Post, Path, Body("planner"));
        var id = created.Body.GetProperty("id").GetString()!;

        Task<Response> Patch(string json) => SendAsync(client, HttpMethod.Patch, $"{Path}/{id}", json);
        await Patch("""{"name":"Outro","icon":"x"}""");
        await Patch("""{"status":"SUSPENDED"}""");
        await Patch("""{"status":"ACTIVE","sort_order":9}""");

        // Nada muda: 200, sem auditoria e sem mexer em updated_at.
        var before = (await SendAsync(client, HttpMethod.Get, Path, null)).Body[0].GetProperty("updated_at").GetString();
        foreach (var json in new[] { "{}", """{"name":"Outro","status":"ACTIVE","sort_order":9}""" })
        {
            var same = await Patch(json);
            Assert.Equal(HttpStatusCode.OK, same.Status);
            Assert.Equal(before, same.Body.GetProperty("updated_at").GetString());
        }

        var events = await ScalarAsync(
            "SELECT string_agg(event_type || ' ' || coalesce(actor_user_id::text,'') || ' ' || coalesce(project_id::text,'') || ' ' || " +
            "(user_id IS NULL)::text || ' ' || metadata::text, E'\\n' ORDER BY event_type, metadata::text) " +
            "FROM auth_audit_log WHERE event_type LIKE 'PROJECT%'");
        var who = $"{adminId} {id} true";
        Assert.Equal(string.Join('\n',
            $$"""PROJECT_CREATED {{who}} {"slug": "planner"}""",
            $$"""PROJECT_STATUS_CHANGED {{who}} {"status": "ACTIVE"}""",
            $$"""PROJECT_STATUS_CHANGED {{who}} {"status": "SUSPENDED"}""",
            $$"""PROJECT_UPDATED {{who}} {"fields": ["name", "icon"]}""",
            $$"""PROJECT_UPDATED {{who}} {"fields": ["sort_order"]}"""), events);
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("url", "\"http://x.example.test\"")]
    [InlineData("url", "\"javascript:alert(1)\"")]
    [InlineData("url", "\"https://u:p@x.example.test\"")]
    [InlineData("url", "\"https://@x.example.test\"")]
    [InlineData("url", "\"https://x.example.test/#a\"")]
    [InlineData("url", "\"https://x.example.test#\"")]
    [InlineData("url", "\"\"")]
    [InlineData("url", "\"https://\"")]
    [InlineData("url", "\"https:///caminho\"")]
    [InlineData("url", "\"https://:443\"")]
    [InlineData("url", "\"https:x.example.test\"")]
    [InlineData("url", "\"https:\\\\\\\\x.example.test\"")]
    [InlineData("url", "\"/relativa\"")]
    [InlineData("url", "\" https://x.example.test\"")]
    [InlineData("url", "\"https://x.example.test/a b\"")]
    [InlineData("url", "7")]
    [InlineData("slug", "\"a\"")]
    [InlineData("slug", "\"-ab\"")]
    [InlineData("slug", "\"Planner\"")]
    [InlineData("slug", "\"com_sublinhado\"")]
    [InlineData("slug", "\"planner\\n\"")]
    [InlineData("slug", "\"a1234567890123456789012345678901234567890\"")]
    [InlineData("name", "\" a \"")]
    [InlineData("name", "\"😀\"")]
    [InlineData("name", "null")]
    [InlineData("sort_order", "\"1\"")]
    [InlineData("sort_order", "1.5")]
    [InlineData("sort_order", "3000000000")]
    [InlineData("status", "\"SUSPENDED\"")]
    public async Task AC_005_1_campo_invalido_na_criacao_da_400_sem_gravar(string field, string value)
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);
        var fields = new Dictionary<string, string>
        {
            ["slug"] = "\"planner\"",
            ["name"] = "\"Planner\"",
            ["url"] = "\"https://x.example.test\""
        };
        fields[field] = value;

        var response = await SendAsync(client, HttpMethod.Post, Path, "{" + string.Join(',', fields.Select(f => $"\"{f.Key}\":{f.Value}")) + "}");

        Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001"), (response.Status, response.Code));
        Assert.Equal("0", await ScalarAsync("SELECT count(*)::text FROM project"));
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_1_limites_de_tamanho_valem_na_validacao_e_no_banco()
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);
        var slug = new string('a', 40);
        var name = string.Concat(Enumerable.Repeat("😀", 160));
        var url = "https://x.example.test/" + new string('a', 2048 - 23);
        var icon = string.Concat(Enumerable.Repeat("😀", 64));
        string Json(string s, string n, string u, string i) => JsonSerializer.Serialize(new { slug = s, name = n, url = u, icon = i });

        foreach (var json in new[] { Json(slug, name + "a", url, icon), Json(slug, name, url + "a", icon), Json(slug, name, url, icon + "a") })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, HttpMethod.Post, Path, json)).Status);
        }

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(client, HttpMethod.Post, Path, Json(slug, name, url, icon))).Status);

        // O banco recusa o mesmo que a validação, mesmo sem passar pela API.
        foreach (var (column, value, constraint) in new[]
        {
            ("slug", "'A_b'", "ck_project_slug"), ("name", "' a '", "ck_project_name"),
            ("url", "'http://x.example.test'", "ck_project_url"), ("url", "'https://u:p@x.example.test'", "ck_project_url"),
            ("url", "'https://x.example.test/#a'", "ck_project_url"), ("url", "'https:///a'", "ck_project_url"),
            ("status", "'OFF'", "ck_project_status")
        })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync($"UPDATE project SET {column} = {value}"));
            Assert.Equal(constraint, ex.ConstraintName);
        }
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("""{"slug":"outro"}""")]
    [InlineData("""{"slug":"planner"}""")]
    [InlineData("""{"url":"http://x.example.test"}""")]
    [InlineData("""{"name":""}""")]
    [InlineData("""{"status":"DELETED"}""")]
    [InlineData("""{"icon":null}""")]
    [InlineData("""{"name":"Valido","url":"https://u@x.example.test"}""")]
    [InlineData("")]
    public async Task AC_005_1_patch_invalido_da_400_e_nada_muda(string json)
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);
        var id = (await SendAsync(client, HttpMethod.Post, Path, Body("planner"))).Body.GetProperty("id").GetString();

        var response = await SendAsync(client, HttpMethod.Patch, $"{Path}/{id}", json);

        Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001"), (response.Status, response.Code));
        Assert.Equal("Projeto|https://x.example.test", await ScalarAsync("SELECT name || '|' || url FROM project"));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_1_id_desconhecido_da_404_e_id_malformado_da_400()
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);

        var unknown = await SendAsync(client, HttpMethod.Patch, $"{Path}/{Guid.NewGuid()}", """{"name":"Novo"}""");
        Assert.Equal((HttpStatusCode.NotFound, "ERR-CTX-008"), (unknown.Status, unknown.Code));

        var malformed = await SendAsync(client, HttpMethod.Patch, $"{Path}/abc", """{"name":"Novo"}""");
        Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001"), (malformed.Status, malformed.Code));
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_1_slug_repetido_e_corrida_dao_um_201_e_o_resto_409()
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SendAsync(client, HttpMethod.Post, Path, Body("planner"))));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Created));
        Assert.Equal(3, results.Count(r => r is { Status: HttpStatusCode.Conflict, Code: "ERR-CTX-005" }));
        var again = await SendAsync(client, HttpMethod.Post, Path, Body("planner"));
        Assert.Equal((HttpStatusCode.Conflict, "ERR-CTX-005"), (again.Status, again.Code));
        Assert.Equal("1|1", await ScalarAsync(
            "SELECT (SELECT count(*) FROM project) || '|' || (SELECT count(*) FROM auth_audit_log WHERE event_type = 'PROJECT_CREATED')"));
    }

    private static string Body(string slug) => $$"""{"slug":"{{slug}}","name":"Projeto","url":"https://x.example.test"}""";

    private static (string?, string?, string?, string?, int, string?) Fields(JsonElement p) =>
        (p.GetProperty("slug").GetString(), p.GetProperty("name").GetString(), p.GetProperty("url").GetString(),
            p.GetProperty("icon").GetString(), p.GetProperty("sort_order").GetInt32(), p.GetProperty("status").GetString());

    private sealed record Response(HttpStatusCode Status, JsonElement Body, string? Location)
    {
        public string? Code => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("code", out var c) ? c.GetString() : null;
    }

    private static async Task<Response> SendAsync(HttpClient client, HttpMethod method, string path, string? json)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text.Length == 0 ? "null" : text);
        return new Response(response.StatusCode, doc.RootElement.Clone(), response.Headers.Location?.OriginalString);
    }

    private async Task<(HttpClient Client, Guid AdminId)> AdminAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        await fixture.CleanDatabaseAsync();
        var id = Guid.NewGuid();
        await ScalarAsync(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, created_at, updated_at) VALUES " +
            $"('{id}', 'admin@example.test', '$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g', 'Admin', 'ACTIVE', 'PLATFORM_ADMIN', now(), now())");
        var token = factory.Services.GetRequiredService<ITokenIssuer>()
            .Issue(new AccessTokenClaims(id, Guid.NewGuid(), PlatformRole.PLATFORM_ADMIN)).AccessToken;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, id);
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }
}
