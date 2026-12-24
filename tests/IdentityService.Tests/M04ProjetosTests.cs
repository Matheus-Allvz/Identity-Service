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
        Assert.True(created.NoStore);
        var id = created.Body.GetProperty("id").GetString()!;
        Assert.Equal($"{Path}/{id}", created.Location);
        Assert.Equal(["id", "slug", "name", "url", "icon", "sort_order", "status", "created_at", "updated_at"],
            created.Body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("planner", "Planner", "https://planner.example.test/app?a=1", "cal", 2, "ACTIVE"), Fields(created.Body));

        // icon e sort_order são opcionais; a lista sai por sort_order e nome.
        foreach (var (slug, name, order) in new[] { ("zeta", "Zeta", 1), ("sigma", "Beta", 2) })
        {
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(client, HttpMethod.Post, Path,
                $$"""{"slug":"{{slug}}","name":"{{name}}","url":"https://{{slug}}.example.test","sort_order":{{order}}}""")).Status);
        }

        var minimal = await SendAsync(client, HttpMethod.Post, Path, """{"slug":"minimo","name":"Mínimo","url":"https://m.example.test"}""");
        Assert.Equal(("", 0), (minimal.Body.GetProperty("icon").GetString(), minimal.Body.GetProperty("sort_order").GetInt32()));
        var list = await SendAsync(client, HttpMethod.Get, Path, null);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.True(list.NoStore);
        Assert.Equal(["minimo", "zeta", "sigma", "planner"], list.Body.EnumerateArray().Select(p => p.GetProperty("slug").GetString()));

        var edited = await SendAsync(client, HttpMethod.Patch, $"{Path}/{id}",
            """{"name":"Agenda","url":"https://agenda.example.test","icon":"","sort_order":-1}""");
        Assert.Equal(HttpStatusCode.OK, edited.Status);
        Assert.True(edited.NoStore);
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
    [InlineData("url", "\"https://good.test\\uFF0Fevil.test\"")]
    [InlineData("url", "\"https://good.test\\uFF20evil.test\"")]
    [InlineData("url", "\"https://\\u2100.test\"")]
    [InlineData("url", "\"https://x.te\\u200Bst\"")]
    [InlineData("url", "\"https://ex\\u0430mple.test\"")]
    [InlineData("url", "\"https://\\u212A.example.test\"")]
    [InlineData("url", "\"https://x.example.test:99999\"")]
    [InlineData("url", "\"https://x%40evil.test\"")]
    [InlineData("url", "\"https://x.example.test/a\\u0001b\"")]
    [InlineData("name", "\"Plan\\u0007ner\"")]
    [InlineData("name", "\"Plan\\u200Bner\"")]
    [InlineData("name", "\"\\u202Erennalp\"")]
    [InlineData("name", "\"Plan\\u200D ner\"")]
    [InlineData("icon", "\"a\\u0007\"")]
    [InlineData("icon", "\"a\\u200Bb\"")]
    [InlineData("icon", "\"\\u200D\"")]
    [InlineData("icon", "\"a\\u200D\"")]
    [InlineData("icon", "\"a\\u200D\\u200Db\"")]
    [InlineData("icon", "\"\\uDB40\\uDC01\"")]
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
        // Chave que a rota não conhece é texto de quem chama: a resposta não a repete.
        Assert.Equal(field == "status" ? null : field, response.Field);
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
            ("url", "U&'https://good.test\\FF0Fevil.test'", "ck_project_url"), ("url", "U&'https://good.test\\FF20evil.test'", "ck_project_url"),
            ("url", "U&'https://\\2100.test'", "ck_project_url"), ("url", "U&'https://x.te\\200Bst'", "ck_project_url"),
            ("url", "U&'https://ex\\0430mple.test'", "ck_project_url"), ("url", "U&'https://\\212A.test'", "ck_project_url"),
            ("url", "'https://x%40evil.test'", "ck_project_url"),
            ("status", "'OFF'", "ck_project_status")
        })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync($"UPDATE project SET {column} = {value}"));
            Assert.Equal(constraint, ex.ConstraintName);
        }
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("https://xn--exmple-cua.test")]
    [InlineData("HTTPS://X.Example.test:8443/caf\u00e9?q=\u00e7")]
    [InlineData("https://[::1]:8443/a")]
    public async Task AC_005_1_host_ascii_e_emoji_composto_sao_aceitos(string url)
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);
        const string name = "Bandeira \U0001F3F3\uFE0F\u200D\U0001F308";
        const string icon = "\U0001F469\u200D\U0001F4BB";

        var response = await SendAsync(client, HttpMethod.Post, Path, JsonSerializer.Serialize(new { slug = "planner", name, url, icon }));

        Assert.Equal(HttpStatusCode.Created, response.Status);
        Assert.Equal(("planner", name, url, icon, 0, "ACTIVE"), Fields(response.Body));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_6_sem_auditoria_o_projeto_nao_e_gravado()
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);
        var id = (await SendAsync(client, HttpMethod.Post, Path, Body("planner"))).Body.GetProperty("id").GetString();

        // NOT VALID: recusa só as linhas novas, e o evento da criação acima fica.
        await ScalarAsync("ALTER TABLE auth_audit_log ADD CONSTRAINT ck_teste_sem_auditoria CHECK (event_type NOT LIKE 'PROJECT%') NOT VALID");
        try
        {
            Assert.Equal(HttpStatusCode.InternalServerError, (await SendAsync(client, HttpMethod.Post, Path, Body("outro"))).Status);
            Assert.Equal(HttpStatusCode.InternalServerError,
                (await SendAsync(client, HttpMethod.Patch, $"{Path}/{id}", """{"name":"Novo","status":"SUSPENDED"}""")).Status);
            Assert.Equal("planner Projeto ACTIVE", await ScalarAsync("SELECT string_agg(slug || ' ' || name || ' ' || status, ',') FROM project"));
        }
        finally
        {
            await ScalarAsync("ALTER TABLE auth_audit_log DROP CONSTRAINT ck_teste_sem_auditoria");
        }
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_6_patches_iguais_em_paralelo_auditam_uma_vez()
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);
        var id = (await SendAsync(client, HttpMethod.Post, Path, Body("planner"))).Body.GetProperty("id").GetString();

        // Ordem forçada: o teste segura a linha até os dois pedidos pararem em uma trava; só então os solta.
        await using var holder = new NpgsqlConnection(fixture.GetConnectionString());
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"SELECT id FROM project WHERE id = '{id}' FOR NO KEY UPDATE", holder, tx))
            await cmd.ExecuteNonQueryAsync();

        var pending = Enumerable.Range(0, 2)
            .Select(_ => Task.Run(() => SendAsync(client, HttpMethod.Patch, $"{Path}/{id}", """{"status":"SUSPENDED"}""")))
            .ToArray();
        for (var i = 0; await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") != "2"; i++)
        {
            Assert.True(i < 500 && !pending.Any(p => p.IsCompleted), "os pedidos não esperaram a trava do projeto");
            await Task.Delay(20);
        }

        await tx.CommitAsync();

        Assert.All(await Task.WhenAll(pending), r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM auth_audit_log WHERE event_type = 'PROJECT_STATUS_CHANGED'"));
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("""{"slug":"outro"}""", null)]
    [InlineData("""{"slug":"planner"}""", null)]
    [InlineData("""{"url":"http://x.example.test"}""", "url")]
    [InlineData("""{"name":""}""", "name")]
    [InlineData("""{"status":"DELETED"}""", "status")]
    [InlineData("""{"sort_order":"1"}""", "sort_order")]
    [InlineData("""{"icon":null}""", "icon")]
    [InlineData("""{"icon":"a\u200Bb"}""", "icon")]
    [InlineData("""{"name":"Valido","url":"https://u@x.example.test"}""", "url")]
    [InlineData("", null)]
    public async Task AC_005_1_patch_invalido_da_400_e_nada_muda(string json, string? field)
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);
        var id = (await SendAsync(client, HttpMethod.Post, Path, Body("planner"))).Body.GetProperty("id").GetString();

        var response = await SendAsync(client, HttpMethod.Patch, $"{Path}/{id}", json);

        Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001", field), (response.Status, response.Code, response.Field));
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
        Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001", (string?)null), (malformed.Status, malformed.Code, malformed.Field));
    }

    /// <summary>O <c>field</c> é um nome da rota, nunca o que veio no pedido.</summary>
    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("""{"slug":"planner","name":"Planner"}""", "url")]
    [InlineData("""{"slug":"planner","name":"Planner","url":"https://x.example.test","name":"SEGREDO"}""", "name")]
    [InlineData("""{"slug":"SEGREDO","name":"","url":""}""", "slug")]
    [InlineData("""{"slug":"planner","name":"SEGREDO\u0000","url":"https://x.example.test"}""", "name")]
    [InlineData("""{"slug":"planner","name":"Planner","url":"https://x.example.test","SEGREDO":1}""", null)]
    [InlineData("""["SEGREDO"]""", null)]
    [InlineData("""{"SEGREDO""", null)]
    public async Task T015_erro_de_validacao_diz_o_campo_e_nunca_o_valor(string json, string? field)
    {
        await using var factory = CreateFactory();
        var (client, _) = await AdminAsync(factory);

        var response = await SendAsync(client, HttpMethod.Post, Path, json);

        Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001", field), (response.Status, response.Code, response.Field));
        Assert.DoesNotContain("SEGREDO", response.Body.GetRawText());
        // Sem campo a apontar, a chave não aparece: quem lê o contrato de antes recebe o mesmo de antes.
        Assert.Equal(field != null, response.Body.TryGetProperty("field", out _));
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
        Assert.Equal((HttpStatusCode.Conflict, "ERR-CTX-005", (string?)null), (again.Status, again.Code, again.Field));
        Assert.Equal("1|1", await ScalarAsync(
            "SELECT (SELECT count(*) FROM project) || '|' || (SELECT count(*) FROM auth_audit_log WHERE event_type = 'PROJECT_CREATED')"));
    }

    private static string Body(string slug) => $$"""{"slug":"{{slug}}","name":"Projeto","url":"https://x.example.test"}""";

    private static (string?, string?, string?, string?, int, string?) Fields(JsonElement p) =>
        (p.GetProperty("slug").GetString(), p.GetProperty("name").GetString(), p.GetProperty("url").GetString(),
            p.GetProperty("icon").GetString(), p.GetProperty("sort_order").GetInt32(), p.GetProperty("status").GetString());

    private sealed record Response(HttpStatusCode Status, JsonElement Body, string? Location, bool NoStore)
    {
        public string? Code => Text("code");
        public string? Field => Text("field");
        private string? Text(string name) => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty(name, out var c) ? c.GetString() : null;
    }

    private static async Task<Response> SendAsync(HttpClient client, HttpMethod method, string path, string? json)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text.Length == 0 ? "null" : text);
        return new Response(response.StatusCode, doc.RootElement.Clone(), response.Headers.Location?.OriginalString,
            response.Headers.CacheControl?.NoStore == true);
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
            .Issue(new AccessTokenClaims(id, fixture.OpenSession(id), PlatformRole.PLATFORM_ADMIN)).AccessToken;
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
