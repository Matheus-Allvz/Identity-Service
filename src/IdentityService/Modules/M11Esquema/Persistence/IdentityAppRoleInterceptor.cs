using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace IdentityService.Modules.M11Esquema.Persistence;

/// <summary>
/// Toda conexão da aplicação assume o papel <c>identity_app</c>, que não faz DDL, não apaga contas e só insere na
/// auditoria. O papel de login do banco pode ter mais poder (é ele que migra).
/// </summary>
public sealed class IdentityAppRoleInterceptor : DbConnectionInterceptor
{
    private const string SetRole = "SET ROLE identity_app";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = SetRole;
        cmd.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SetRole;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
