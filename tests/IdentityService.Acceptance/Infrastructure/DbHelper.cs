using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Npgsql;
using StackExchange.Redis;

namespace IdentityService.Acceptance.Infrastructure;

public static class DbHelper
{
    public static async Task LimparAsync(string connectionString, IConnectionMultiplexer redis)
    {
        // Limpeza PostgreSQL
        await using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync();
            var sql = "TRUNCATE user_account, refresh_token, auth_audit_log CASCADE;";
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        // Limpeza Redis (FLUSHDB)
        var endpoints = redis.GetEndPoints();
        if (endpoints.Length > 0)
        {
            var server = redis.GetServer(endpoints[0]);
            await server.FlushDatabaseAsync();
        }
    }

    public static async Task<string> GerarPasswordHashArgon2idAsync(string password, byte[]? salt = null)
    {
        var saltBytes = salt ?? RandomNumberGenerator.GetBytes(16);
        using var argon2 = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            MemorySize = 19456,
            Iterations = 2,
            DegreeOfParallelism = 1,
            Salt = saltBytes
        };

        var hashBytes = await argon2.GetBytesAsync(32);
        var saltB64 = Convert.ToBase64String(saltBytes).TrimEnd('=');
        var hashB64 = Convert.ToBase64String(hashBytes).TrimEnd('=');
        return $"$argon2id$v=19$m=19456,t=2,p=1${saltB64}${hashB64}";
    }

    public static async Task InserirUserAccountAsync(
        string cs,
        Guid id,
        string email,
        string passwordHash,
        string name,
        string status = "ACTIVE",
        string platformRole = "NONE",
        int failedLoginAttempts = 0,
        DateTimeOffset? lockedUntil = null,
        DateTimeOffset? createdAt = null)
    {
        var now = createdAt ?? DateTimeOffset.UtcNow;
        if (!passwordHash.StartsWith("$argon2id$v=19$m=19456,t=2,p=1$"))
        {
            passwordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2hkYXRhMTIzNDU2Nzg5MDEyMzQ1Njc4OTA";
        }
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        var sql = @"INSERT INTO user_account(id, email, password_hash, name, status, platform_role, failed_login_attempts, locked_until, created_at, updated_at)
                    VALUES (@id, @email, @passwordHash, @name, @status, @platformRole, @failedLoginAttempts, @lockedUntil, @now, @now);";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("email", email.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("passwordHash", passwordHash);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("platformRole", platformRole);
        cmd.Parameters.AddWithValue("failedLoginAttempts", failedLoginAttempts);
        cmd.Parameters.AddWithValue("lockedUntil", (object?)lockedUntil ?? DBNull.Value);
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task InserirRefreshTokenAsync(
        string cs,
        Guid id,
        Guid familyId,
        Guid userId,
        string tokenHash,
        string status,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt,
        Guid? replacedById = null,
        DateTimeOffset? consumedAt = null,
        DateTimeOffset? revokedAt = null)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        var sql = @"INSERT INTO refresh_token(id, family_id, user_id, token_hash, status, replaced_by_id, view_mode, allowed_tenants, expires_at, consumed_at, revoked_at, created_at)
                    VALUES (@id, @familyId, @userId, @tokenHash, @status, @replacedById, 'NONE', '{}', @expiresAt, @consumedAt, @revokedAt, @createdAt);";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("familyId", familyId);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("tokenHash", tokenHash);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("replacedById", (object?)replacedById ?? DBNull.Value);
        cmd.Parameters.AddWithValue("expiresAt", expiresAt);
        cmd.Parameters.AddWithValue("consumedAt", (object?)consumedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("revokedAt", (object?)revokedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("createdAt", createdAt);
        await cmd.ExecuteNonQueryAsync();
    
    }
}
