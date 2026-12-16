using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M00Transversal.Auth;

/// <summary>
/// Catálogo fixo de permissões por escopo (gestão de usuários, TDD §4.6.9): as permissões semeadas mais as novas
/// desta feature. Um papel só pode ter permissões do catálogo do seu escopo. Ampliar o catálogo é mudança de código.
/// </summary>
public static class PermissionCatalog
{
    // BUYER
    public const string DemandaCriar = "demanda:criar";
    public const string DemandaListar = "demanda:listar";
    public const string LeilaoParticipar = "leilao:participar";
    public const string PedidoVisualizar = "pedido:visualizar";

    // SUPPLIER
    public const string EstoqueAtualizar = "estoque:atualizar";
    public const string FornecimentoPublicar = "fornecimento:publicar";
    public const string LeilaoLance = "leilao:lance";
    public const string PedidoConfirmar = "pedido:confirmar";

    // CARRIER
    public const string FreteCotar = "frete:cotar";
    public const string FreteVisualizar = "frete:visualizar";
    public const string TransportadoraConfigurar = "transportadora:configurar";

    // TENANT_ADMIN
    public const string MapaVisualizar = "mapa:visualizar";
    public const string MembroListar = "membro:listar";
    public const string MembroVincular = "membro:vincular";
    public const string MembroEditar = "membro:editar";
    public const string MembroRemover = "membro:remover";
    public const string TenantCriar = "tenant:criar";
    public const string TenantListar = "tenant:listar";
    public const string UsuarioCriar = "usuario:criar";
    public const string UsuarioSuspender = "usuario:suspender";
    public const string AuditoriaLer = "auditoria:ler";
    public const string PapelGerenciar = "papel:gerenciar";

    /// <summary>Permissões criadas pela gestão de usuários (entram no GROUP_MANAGER pela migração AddUserManagement).</summary>
    public static IReadOnlySet<string> NewPermissions { get; } =
        new HashSet<string>(StringComparer.Ordinal) { MembroEditar, MembroRemover, AuditoriaLer, PapelGerenciar };

    public static IReadOnlyDictionary<OperationalScope, IReadOnlySet<string>> ByScope { get; } =
        new Dictionary<OperationalScope, IReadOnlySet<string>>
        {
            [OperationalScope.BUYER] = Set(DemandaCriar, DemandaListar, LeilaoParticipar, PedidoVisualizar),
            [OperationalScope.SUPPLIER] = Set(EstoqueAtualizar, FornecimentoPublicar, LeilaoLance, PedidoConfirmar),
            [OperationalScope.CARRIER] = Set(FreteCotar, FreteVisualizar, TransportadoraConfigurar),
            [OperationalScope.TENANT_ADMIN] = Set(MapaVisualizar, MembroListar, MembroVincular, MembroEditar, MembroRemover,
                TenantCriar, TenantListar, UsuarioCriar, UsuarioSuspender, AuditoriaLer, PapelGerenciar),
        };

    /// <summary>Verdadeiro se a permissão pertence ao catálogo do escopo (comparação exata, sensível a maiúsculas).</summary>
    public static bool IsAllowed(OperationalScope scope, string permission) =>
        ByScope.TryGetValue(scope, out var permissions) && permissions.Contains(permission);

    private static HashSet<string> Set(params string[] permissions) => new(permissions, StringComparer.Ordinal);
}
