using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using M11Module = IdentityService.Modules.M11Esquema.ModuleRegistration;

namespace IdentityService.Tests;

[Trait("Fase", "F00")]
[Collection("SharedContainers")]
public class M11EsquemaTests
{
    private readonly TestcontainersFixture _fixture;

    public M11EsquemaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 60000)]
    public async Task CA_19_1_Borda_MigracaoNumaBaseDeDadosVazia()
    {
        // 1. Criar uma base de dados limpa temporária no PostgreSQL
        var masterConnStr = _fixture.GetConnectionString();
        var tempDbName = $"identity_test_ca191_{Guid.NewGuid():N}";

        await using (var masterConn = new NpgsqlConnection(masterConnStr))
        {
            await masterConn.OpenAsync();
            await using var cmd = masterConn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{tempDbName}\";";
            await cmd.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(masterConnStr)
        {
            Database = tempDbName
        };
        var tempConnStr = builder.ConnectionString;

        try
        {
            // 2. Quando arranque invoca Database.MigrateAsync()
            await M11Module.MigrateDatabaseAsync(tempConnStr);

            // 3. Então só existem as tabelas do serviço (e o histórico de migrações), sem RLS nem política
            await using (var conn = new NpgsqlConnection(tempConnStr))
            {
                await conn.OpenAsync();

                async Task<string> ScalarAsync(string sql)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    return Convert.ToString(await cmd.ExecuteScalarAsync())!;
                }

                Assert.Equal("__EFMigrationsHistory,auth_audit_log,project,project_access,recovery_code,refresh_token,user_account", await ScalarAsync(
                    "SELECT string_agg(tablename, ',' ORDER BY tablename COLLATE \"C\") FROM pg_tables WHERE schemaname = 'public'"));
                Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM pg_policies"));
                Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM pg_class WHERE relrowsecurity OR relforcerowsecurity"));

                // Sessão sem campos de contexto; auditoria com o projeto (sem chave estrangeira) no lugar de tenant e grupo
                const string Colunas = "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = ";
                Assert.Equal("consumed_at,created_at,expires_at,family_id,id,origin_ip,replaced_by_id,revoked_at,status,token_hash,user_id",
                    await ScalarAsync(Colunas + "'refresh_token'"));
                Assert.Equal("actor_user_id,correlation_id,created_at,event_type,id,ip_address,metadata,project_id,user_id",
                    await ScalarAsync(Colunas + "'auth_audit_log'"));
                Assert.Equal("uuid|YES", await ScalarAsync(
                    "SELECT data_type || '|' || is_nullable FROM information_schema.columns WHERE table_name = 'auth_audit_log' AND column_name = 'project_id'"));
                Assert.Equal("fk_auth_audit_log_actor_user_id,fk_auth_audit_log_user_id", await ScalarAsync(
                    "SELECT string_agg(conname, ',' ORDER BY conname) FROM pg_constraint WHERE contype = 'f' AND conrelid = 'auth_audit_log'::regclass"));

                // Papel da aplicação: existe, DELETE só em project_access (e nela só o papel muda) e recovery_code (só o uso muda) e sem UPDATE na auditoria
                Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM pg_roles WHERE rolname = 'identity_app'"));
                Assert.Equal(
                    "auth_audit_log:INSERT,auth_audit_log:SELECT,project:INSERT,project:SELECT,project:UPDATE,project_access:DELETE,project_access:INSERT,project_access:SELECT,recovery_code:DELETE,recovery_code:INSERT,recovery_code:SELECT,refresh_token:INSERT,refresh_token:SELECT,refresh_token:UPDATE,user_account:INSERT,user_account:SELECT,user_account:UPDATE",
                    await ScalarAsync("SELECT string_agg(table_name || ':' || privilege_type, ',' ORDER BY table_name, privilege_type) FROM information_schema.role_table_grants WHERE grantee = 'identity_app'"));
                Assert.Equal("role", await ScalarAsync(
                    "SELECT string_agg(column_name, ',') FROM information_schema.column_privileges WHERE grantee = 'identity_app' AND table_name = 'project_access' AND privilege_type = 'UPDATE'"));
                Assert.Equal("used_at", await ScalarAsync(
                    "SELECT string_agg(column_name, ',') FROM information_schema.column_privileges WHERE grantee = 'identity_app' AND table_name = 'recovery_code' AND privilege_type = 'UPDATE'"));
            }

            // 4. E arranque conclui com 200 em GET /.well-known/jwks.json
            var appBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing"
            });
            appBuilder.WebHost.UseTestServer();
            appBuilder.Configuration["DB_CONNECTION_STRING"] = tempConnStr;
            appBuilder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();

            appBuilder.Services.AddM00Transversal(appBuilder.Configuration);
            appBuilder.Services.AddM07Chaves();
            appBuilder.Services.AddM08Acessos();
            appBuilder.Services.AddM11Esquema(appBuilder.Configuration);

            var app = appBuilder.Build();
            app.UseM00Transversal();
            app.MapM07Chaves();
            await app.StartAsync();

            var client = app.GetTestClient();
            var response = await client.GetAsync("/.well-known/jwks.json");
            var content = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"Status {response.StatusCode}, Body: {content}");
            await app.StopAsync();
        }
        finally
        {
            // Limpar base temporária
            await using var masterConn = new NpgsqlConnection(masterConnStr);
            await masterConn.OpenAsync();
            await using var cmd = masterConn.CreateCommand();
            cmd.CommandText = $"DROP DATABASE IF EXISTS \"{tempDbName}\" WITH (FORCE);";
            await cmd.ExecuteNonQueryAsync();
        }
    }

    [Fact(Timeout = 60000)]
    public async Task CA_19_2_Borda_IdempotenciaDaMigracaoEmReinicio()
    {
        var connStr = _fixture.GetConnectionString();

        async Task<long> MigracoesAsync()
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM \"__EFMigrationsHistory\";";
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        // Quando o serviço reinicia e migra de novo uma base já migrada, nenhuma migração nova é aplicada
        var antes = await MigracoesAsync();
        Assert.True(antes >= 1);
        await M11Module.MigrateDatabaseAsync(connStr);
        Assert.Equal(antes, await MigracoesAsync());

        // E arranque conclui com 200 em GET /.well-known/jwks.json
        var appBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing"
        });
        appBuilder.WebHost.UseTestServer();
        appBuilder.Configuration["DB_CONNECTION_STRING"] = connStr;
        appBuilder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();

        appBuilder.Services.AddM00Transversal(appBuilder.Configuration);
        appBuilder.Services.AddM07Chaves();
        appBuilder.Services.AddM08Acessos();
        appBuilder.Services.AddM11Esquema(appBuilder.Configuration);

        var app = appBuilder.Build();
        app.UseM00Transversal();
        app.MapM07Chaves();
        await app.StartAsync();

        var client = app.GetTestClient();
        var response = await client.GetAsync("/.well-known/jwks.json");
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Status {response.StatusCode}, Body: {content}");
        await app.StopAsync();
    }

    [Theory(Timeout = 60000)]
    [InlineData("")]
    [InlineData("Host=127.0.0.1;Port=5433;Database=identity;Username=invalido;Timeout=1;CommandTimeout=1")]
    public async Task CA_19_3_Borda_FalhaArranqueSemConfiguracaoBaseDados(string configuracao)
    {
        var dllPath = Path.Combine(AppContext.BaseDirectory, "IdentityService.dll");
        if (!File.Exists(dllPath))
        {
            dllPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../src/IdentityService/bin/Debug/net10.0/IdentityService.dll"));
        }

        Assert.True(File.Exists(dllPath), $"IdentityService.dll não encontrado em {dllPath}");

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{dllPath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["DB_CONNECTION_STRING"] = configuracao;
        psi.Environment["REDIS_CONNECTION_STRING"] = "127.0.0.1:6379";

        using var owned = OwnedProcess.Start(psi);
        var process = owned.Process;
        Assert.NotNull(process);

        var exited = await Task.Run(() => process.WaitForExit(30000));
        Assert.True(exited, "O processo não encerrou no tempo esperado.");
        Assert.Equal(1, process.ExitCode);
        Assert.True(process.HasExited, "A aplicação não deve continuar em execução nem abrir portas de atendimento.");
    }

    [Fact(Timeout = 60000)]
    public async Task CA_19_4_Borda_IntegridadeReferencial_OnDeleteRestrict()
    {
        await _fixture.CleanDatabaseAsync();

        var userId = Guid.Parse("01900000-0000-7000-8000-000000000020");
        var now = DateTimeOffset.UtcNow;

        await using (var db = _fixture.CreateDbContext())
        {
            db.UserAccounts.Add(new UserAccount
            {
                Id = userId,
                Email = "user.restrict@example.test",
                PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g",
                Name = "Utilizador Teste Restrict",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(),
                FamilyId = Guid.NewGuid(),
                UserId = userId,
                TokenHash = new string('a', 64),
                CreatedAt = now,
                ExpiresAt = now.AddDays(7)
            });
            await db.SaveChangesAsync();
        }

        // DELETE direto numa conta com sessão falha com violação de chave estrangeira (SQLSTATE 23503)
        await using (var conn = new NpgsqlConnection(_fixture.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM user_account WHERE id = @id;";
            cmd.Parameters.AddWithValue("id", userId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal("23503", ex.SqlState);
        }
    }

    [Fact(Timeout = 60000)]
    public async Task CA_19_5_Borda_PrivilegiosRestritosIdentityApp()
    {
        var connStr = _fixture.GetConnectionString();

        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();

        // Verificar que identity_app não possui privilégios de DDL
        await using (var setRoleCmd = conn.CreateCommand())
        {
            setRoleCmd.CommandText = "SET ROLE identity_app;";
            await setRoleCmd.ExecuteNonQueryAsync();
        }

        // Tentar instrução DDL (CREATE TABLE) como identity_app deve ser rejeitada com 42501 (insufficient_privilege)
        await using (var ddlCmd = conn.CreateCommand())
        {
            ddlCmd.CommandText = "CREATE TABLE tent_ddl_proibida (id uuid PRIMARY KEY);";
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ddlCmd.ExecuteNonQueryAsync());
            Assert.Equal("42501", ex.SqlState);
        }

        // Restaurar role
        await using (var resetRoleCmd = conn.CreateCommand())
        {
            resetRoleCmd.CommandText = "RESET ROLE;";
            await resetRoleCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact(Timeout = 60000)]
    public async Task CA_19_6_Borda_RegistoDbContextContainerDi()
    {
        var inMemoryConfig = new Dictionary<string, string?>
        {
            ["DB_CONNECTION_STRING"] = _fixture.GetConnectionString(),
            ["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString(),
            ["ASPNETCORE_ENVIRONMENT"] = "Testing"
        };

        var config = new ConfigurationBuilder().AddInMemoryCollection(inMemoryConfig).Build();
        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(config);
        services.AddM00Transversal(config);
        services.AddM07Chaves();
        services.AddM08Acessos();
        services.AddM11Esquema(config);

        var sp = services.BuildServiceProvider();

        // 1. Resolução em dois escopos distintos
        IdentityDbContext db1;
        IdentityDbContext db2;

        using (var scope1 = sp.CreateScope())
        {
            db1 = scope1.ServiceProvider.GetRequiredService<IdentityDbContext>();
            Assert.NotNull(db1);

            // Verificar interceptores associados
            var interceptorAggregator = ((IInfrastructure<IServiceProvider>)db1).Instance.GetService<IInterceptors>();
            Assert.NotNull(interceptorAggregator);

            // Resolução dentro do mesmo escopo devolve a mesma instância (Scoped)
            var db1SameScope = scope1.ServiceProvider.GetRequiredService<IdentityDbContext>();
            Assert.Same(db1, db1SameScope);
        }

        using (var scope2 = sp.CreateScope())
        {
            db2 = scope2.ServiceProvider.GetRequiredService<IdentityDbContext>();
            Assert.NotNull(db2);
        }

        // Instâncias em escopos distintos são diferentes (Scoped sem pooling)
        Assert.NotSame(db1, db2);
        Assert.Equal(typeof(IdentityDbContext), db1.GetType());
        Assert.Equal(typeof(IdentityDbContext), db2.GetType());

        await Task.CompletedTask;
    }
}
