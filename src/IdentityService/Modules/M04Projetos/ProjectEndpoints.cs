using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M04Projetos;

/// <summary>
/// EP-52 (ADR-27 §2.4): cadastro, edição e suspensão de projetos, só para PLATFORM_ADMIN. Os limites daqui são os de
/// <c>project</c> no banco; texto é contado em caracteres Unicode, como o <c>char_length</c>.
/// </summary>
public static partial class ProjectEndpoints
{
    public const string Path = "/api/v1/projects";

    private static readonly HashSet<string> CreateKeys = new(StringComparer.Ordinal) { "slug", "name", "url", "icon", "sort_order" };
    private static readonly string[] RequiredCreateKeys = ["slug", "name", "url"];

    // Sem "slug": ele não muda depois de criado.
    private static readonly HashSet<string> UpdateKeys = new(StringComparer.Ordinal) { "name", "url", "icon", "sort_order", "status" };

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,39}\z")]
    private static partial Regex SlugRegex();

    // https absoluta, sem usuário, fragmento, espaço ou controle. Host só ASCII (IDN em punycode): barra ou arroba de
    // largura total, caractere invisível e letra de outro alfabeto não passam. Sem IgnoreCase, que casa o sinal Kelvin com "k".
    [GeneratedRegex(@"^[Hh][Tt][Tt][Pp][Ss]://(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9._-]+)(:[0-9]{1,5})?([/?][^#\s\p{Cc}]*)?\z")]
    private static partial Regex UrlRegex();

    public static async Task<IResult> ListAsync(HttpContext httpContext, IdentityDbContext dbContext, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        var projects = await dbContext.Projects.AsNoTracking()
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ThenBy(p => p.Slug)
            .ToListAsync(cancellationToken);
        return Results.Ok(projects.Select(ToResponse));
    }

    public static async Task<IResult> CreateAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var root = await StrictJson.ReadObjectAsync(httpContext.Request, CreateKeys, RequiredCreateKeys);

        var slug = StrictJson.ReadString(root, "slug");
        if (!SlugRegex().IsMatch(slug))
        {
            throw Invalid();
        }

        var now = timeProvider.GetUtcNow();
        var project = new Project
        {
            Id = Guid.CreateVersion7(now),
            Slug = slug,
            Name = ReadName(root),
            Url = ReadUrl(root),
            Icon = root.TryGetProperty("icon", out _) ? ReadIcon(root) : string.Empty,
            SortOrder = root.TryGetProperty("sort_order", out _) ? ReadSortOrder(root) : 0,
            CreatedAt = now,
            UpdatedAt = now
        };

        dbContext.Projects.Add(project);
        auditLog.Append(AuditEventType.PROJECT_CREATED, null, authContext.UserId, project.Id, new { slug });

        // Projeto e auditoria na mesma transação (um só SaveChanges). O slug repetido é o índice único que decide, e o
        // GlobalExceptionHandlerMiddleware converte em ERR-CTX-005.
        await dbContext.SaveChangesAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Created($"{Path}/{project.Id:D}", ToResponse(project));
    }

    public static async Task<IResult> UpdateAsync(
        string id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(id, "D", out var projectId))
        {
            throw Invalid();
        }

        var root = await StrictJson.ReadObjectAsync(httpContext.Request, UpdateKeys, requiredKeys: []);
        bool Has(string key) => root.TryGetProperty(key, out _);

        // Tudo é validado antes de tocar no banco.
        var name = Has("name") ? ReadName(root) : null;
        var url = Has("url") ? ReadUrl(root) : null;
        var icon = Has("icon") ? ReadIcon(root) : null;
        int? sortOrder = Has("sort_order") ? ReadSortOrder(root) : null;
        ProjectStatus? status = Has("status") ? ReadStatus(root) : null;

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Trava a linha: dois PATCH iguais ao mesmo tempo auditam a mudança uma vez só.
        var project = await dbContext.Projects
            .FromSql($"SELECT * FROM project WHERE id = {projectId} FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        var fields = new List<string>();
        if (name is not null && name != project.Name) { project.Name = name; fields.Add("name"); }
        if (url is not null && url != project.Url) { project.Url = url; fields.Add("url"); }
        if (icon is not null && icon != project.Icon) { project.Icon = icon; fields.Add("icon"); }
        if (sortOrder is { } order && order != project.SortOrder) { project.SortOrder = order; fields.Add("sort_order"); }
        var statusChanged = status is not null && status != project.Status;

        if (fields.Count > 0)
        {
            auditLog.Append(AuditEventType.PROJECT_UPDATED, null, authContext.UserId, projectId, new { fields });
        }

        if (statusChanged)
        {
            project.Status = status!.Value;
            auditLog.Append(AuditEventType.PROJECT_STATUS_CHANGED, null, authContext.UserId, projectId,
                new { status = project.Status.ToString() });
        }

        if (fields.Count > 0 || statusChanged)
        {
            project.UpdatedAt = timeProvider.GetUtcNow();
            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(ToResponse(project));
    }

    private static string ReadName(JsonElement root)
    {
        var name = StrictJson.ReadString(root, "name").Trim();
        return Length(name) is >= 2 and <= 160 && IsClean(name) ? name : throw Invalid();
    }

    private static string ReadUrl(JsonElement root)
    {
        var url = StrictJson.ReadString(root, "url");
        // O regex fecha o que o Uri aceita com folga (barra invertida, "https:host", espaço); o Uri recusa host e porta ruins.
        return Length(url) <= 2048 && UrlRegex().IsMatch(url) && Uri.TryCreate(url, UriKind.Absolute, out _)
            ? url
            : throw Invalid();
    }

    private static string ReadIcon(JsonElement root)
    {
        var icon = StrictJson.ReadString(root, "icon");
        return Length(icon) <= 64 && IsClean(icon) ? icon : throw Invalid();
    }

    private static int ReadSortOrder(JsonElement root)
    {
        var value = root.GetProperty("sort_order");
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var order) ? order : throw Invalid();
    }

    private static ProjectStatus ReadStatus(JsonElement root) => StrictJson.ReadString(root, "status") switch
    {
        nameof(ProjectStatus.ACTIVE) => ProjectStatus.ACTIVE,
        nameof(ProjectStatus.SUSPENDED) => ProjectStatus.SUSPENDED,
        _ => throw Invalid()
    };

    // Sem controle (Cc) nem formatação invisível (Cf). Exceção: o U+200D que une emoji composto, entre dois visíveis.
    private static bool IsClean(string text)
    {
        var runes = text.EnumerateRunes().ToArray();
        static bool Hidden(Rune r) => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format;
        static bool Visible(Rune r) => !Hidden(r) && !Rune.IsWhiteSpace(r);
        return !runes.Where((r, i) => Hidden(r) &&
            !(r.Value == 0x200D && i > 0 && i < runes.Length - 1 && Visible(runes[i - 1]) && Visible(runes[i + 1]))).Any();
    }

    private static int Length(string text) => text.EnumerateRunes().Count();

    private static ApiErrorException Invalid() => new("ERR-VAL-001", "Pedido inválido ou malformado");

    private static object ToResponse(Project p) => new
    {
        id = p.Id.ToString("D"),
        slug = p.Slug,
        name = p.Name,
        url = p.Url,
        icon = p.Icon,
        sort_order = p.SortOrder,
        status = p.Status.ToString(),
        created_at = p.CreatedAt.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        updated_at = p.UpdatedAt.ToString("yyyy-MM-ddTHH:mm:ssZ")
    };
}
