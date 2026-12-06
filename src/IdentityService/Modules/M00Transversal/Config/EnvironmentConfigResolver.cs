using Npgsql;

namespace IdentityService.Modules.M00Transversal.Config;

public static class EnvironmentConfigResolver
{
    public static string? ResolvePostgresConnectionString(IConfiguration configuration)
    {
        var direct = configuration["DB_CONNECTION_STRING"];
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        var schema = configuration["DB_SCHEMA"];

        var dbHost = configuration["DB_HOST"];
        if (!string.IsNullOrWhiteSpace(dbHost))
        {
            var dbPort = configuration["DB_PORT"];
            var port = int.TryParse(dbPort, out var parsedPort) && parsedPort > 0 ? parsedPort : 5432;

            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = dbHost.Trim(),
                Port = port,
                Database = configuration["DB_NAME"]?.Trim() ?? string.Empty,
                Username = configuration["DB_USER"]?.Trim() ?? string.Empty,
                Password = configuration["DB_PASSWORD"] ?? string.Empty
            };

            var sslModeRaw = configuration["DB_SSLMODE"];
            if (string.IsNullOrWhiteSpace(sslModeRaw))
            {
                sslModeRaw = configuration["PGSSLMODE"];
            }
            if (!string.IsNullOrWhiteSpace(sslModeRaw))
            {
                builder.SslMode = ParseSslMode(sslModeRaw.Trim());
            }

            if (!string.IsNullOrWhiteSpace(schema))
            {
                builder.SearchPath = $"{schema.Trim()},public";
            }

            return builder.ConnectionString;
        }

        var databaseUrl = configuration["DATABASE_URL"];
        if (!string.IsNullOrWhiteSpace(databaseUrl))
        {
            return ParsePostgresUri(databaseUrl.Trim(), schema);
        }

        return null;
    }

    public static string? ResolveRedisConnectionString(IConfiguration configuration)
    {
        var direct = configuration["REDIS_CONNECTION_STRING"];
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        var redisHost = configuration["REDIS_HOST"];
        if (!string.IsNullOrWhiteSpace(redisHost))
        {
            var redisPort = configuration["REDIS_PORT"];
            var port = string.IsNullOrWhiteSpace(redisPort) ? "6379" : redisPort.Trim();
            var password = configuration["REDIS_PASSWORD"];

            var connStr = $"{redisHost.Trim()}:{port}";
            if (!string.IsNullOrWhiteSpace(password))
            {
                connStr += $",password={password}";
            }

            return connStr;
        }

        var redisUrl = configuration["REDIS_URL"];
        if (!string.IsNullOrWhiteSpace(redisUrl))
        {
            return ParseRedisUri(redisUrl.Trim());
        }

        return null;
    }

    /// <summary>
    /// PORT define a porta de escuta e tem prioridade sobre ASPNETCORE_HTTP_PORTS (a imagem aspnet já traz 8080).
    /// Só ASPNETCORE_URLS, definida de propósito, a substitui. Sem PORT válida o comportamento é o de sempre.
    /// </summary>
    public static bool TryGetListenPort(IConfiguration configuration, out int port)
    {
        port = 0;

        if (!string.IsNullOrWhiteSpace(configuration["ASPNETCORE_URLS"]))
        {
            return false;
        }

        var rawPort = configuration["PORT"];
        return int.TryParse(rawPort, out port) && port is > 0 and <= 65535;
    }

    private static SslMode ParseSslMode(string value)
    {
        // Aceita os nomes do libpq (disable, allow, prefer, require, verify-ca, verify-full) e os do Npgsql.
        var normalized = value.Replace("-", string.Empty).Replace("_", string.Empty);
        if (Enum.TryParse<SslMode>(normalized, ignoreCase: true, out var mode) && Enum.IsDefined(mode))
        {
            return mode;
        }

        throw new FormatException(
            "DB_SSLMODE/PGSSLMODE inválida: use disable, allow, prefer, require, verify-ca ou verify-full.");
    }

    private static string ParsePostgresUri(string databaseUrl, string? schema)
    {
        if (!Uri.TryCreate(databaseUrl, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals("postgres", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("postgresql", StringComparison.OrdinalIgnoreCase)))
        {
            throw new FormatException("DATABASE_URL inválida: esperado esquema postgres:// ou postgresql://.");
        }

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'))
        };

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            builder.Username = Uri.UnescapeDataString(parts[0]);
            if (parts.Length > 1)
            {
                builder.Password = Uri.UnescapeDataString(parts[1]);
            }
        }

        if (!string.IsNullOrWhiteSpace(uri.Query))
        {
            var query = uri.Query.TrimStart('?');
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                var key = Uri.UnescapeDataString(kv[0]);
                var val = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;

                if (key.Equals("sslmode", StringComparison.OrdinalIgnoreCase) &&
                    Enum.TryParse<SslMode>(val, ignoreCase: true, out var sslMode))
                {
                    builder.SslMode = sslMode;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(schema))
        {
            builder.SearchPath = $"{schema.Trim()},public";
        }

        return builder.ConnectionString;
    }

    private static string ParseRedisUri(string redisUrl)
    {
        if (!Uri.TryCreate(redisUrl, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals("redis", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase)))
        {
            throw new FormatException("REDIS_URL inválida: esperado esquema redis:// ou rediss://.");
        }

        var port = uri.Port > 0 ? uri.Port : 6379;
        var parts = new List<string> { $"{uri.Host}:{port}" };

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var userInfoParts = uri.UserInfo.Split(':', 2);
            if (userInfoParts.Length == 2)
            {
                var user = Uri.UnescapeDataString(userInfoParts[0]);
                var pass = Uri.UnescapeDataString(userInfoParts[1]);
                if (!string.IsNullOrEmpty(user))
                {
                    parts.Add($"user={user}");
                }
                if (!string.IsNullOrEmpty(pass))
                {
                    parts.Add($"password={pass}");
                }
            }
            else
            {
                var pass = Uri.UnescapeDataString(userInfoParts[0]);
                if (!string.IsNullOrEmpty(pass))
                {
                    parts.Add($"password={pass}");
                }
            }
        }

        if (uri.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add("ssl=true");
        }

        return string.Join(",", parts);
    }
}
