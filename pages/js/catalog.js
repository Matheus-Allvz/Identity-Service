/**
 * Identity-Service 12 Actions & API Catalog
 * Full catalog of endpoints according to Pipeline-Acoes-Test-Page.md
 */

export const ENDPOINT_CATALOG = [
  // --- INFRAESTRUTURA & CRIPTOGRAFIA ---
  {
    id: 'a01-health-live',
    code: 'A01',
    category: 'Infra / Observabilidade',
    name: 'Liveness Probe (/health/live)',
    method: 'GET',
    path: '/health/live',
    authRequired: false,
    headers: {
      Accept: 'application/json'
    },
    body: null,
    summary: 'Verifica se o processo Kestrel (.NET 10) está ativo e respondendo.'
  },
  {
    id: 'a02-health-ready',
    code: 'A02',
    category: 'Infra / Observabilidade',
    name: 'Readiness Probe (/health/ready)',
    method: 'GET',
    path: '/health/ready',
    authRequired: false,
    headers: {
      Accept: 'application/json'
    },
    body: null,
    summary: 'Audita a conectividade com PostgreSQL 17, Redis 7.4 e backing services.'
  },
  {
    id: 'a03-jwks',
    code: 'A03',
    category: 'Infra / Observabilidade',
    name: 'JWKS Público (/.well-known/jwks.json)',
    method: 'GET',
    path: '/.well-known/jwks.json',
    authRequired: false,
    headers: {
      Accept: 'application/json'
    },
    body: null,
    summary: 'Expõe as chaves públicas RSA (RS256) ativas para validação de tokens nos microsserviços.'
  },

  {
    id: 'a15-openapi',
    code: 'A15',
    unavailableEnvs: ['AWS'],
    unavailableNote: 'Documentação indisponível pelo gateway da AWS; veja na VPS.',
    category: 'Infra / Observabilidade',
    name: 'Contrato OpenAPI 3.1 (/openapi.json)',
    method: 'GET',
    path: '/openapi.json',
    authRequired: false,
    headers: {
      Accept: 'application/json'
    },
    body: null,
    summary: 'Documento OpenAPI 3.1 de todas as rotas, importável no Postman/Insomnia. Versão navegável em /swagger.'
  },
  // --- AUTENTICAÇÃO & SESSÃO B2B ---
  {
    id: 'a04-login',
    code: 'A04',
    category: 'Autenticação & Sessão B2B',
    name: 'Login B2B (/api/v1/auth/login)',
    method: 'POST',
    path: '/api/v1/auth/login',
    authRequired: false,
    headers: {
      'Content-Type': 'application/json'
    },
    body: {
      email: '{{email}}',
      password: '{{password}}'
    },
    summary: 'Autentica com Argon2id, retorna tempToken (view_mode: NONE) e available_contexts.'
  },
  {
    id: 'a16-login-auto-context',
    code: 'A16',
    category: 'Autenticação & Sessão B2B',
    name: 'Login com Contexto (/api/v1/auth/login)',
    method: 'POST',
    path: '/api/v1/auth/login',
    authRequired: false,
    headers: {
      'Content-Type': 'application/json'
    },
    body: {
      email: '{{email}}',
      password: '{{password}}',
      target_tenant_id: '{{tenantId}}',
      target_scope: 'TENANT_ADMIN'
    },
    summary: 'Login e ativação de contexto SINGLE numa só chamada (opt-in). Alternativa: auto_context: true para quem tem um único vínculo.'
  },  {
    id: 'a05-switch-context',
    code: 'A05',
    category: 'Autenticação & Sessão B2B',
    name: 'Comutar Contexto (/api/v1/auth/switch-context)',
    method: 'POST',
    path: '/api/v1/auth/switch-context',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      target_tenant_id: '{{tenantId}}',
      target_scope: 'TENANT_ADMIN',
      view_mode: 'SINGLE'
    },
    summary: 'Comuta a sessão para uma filial/empresa e escopo ativo (SINGLE ou MACRO_GROUP).'
  },
  {
    id: 'a06-refresh',
    code: 'A06',
    category: 'Autenticação & Sessão B2B',
    name: 'Rotação de Refresh Token (/api/v1/auth/refresh)',
    method: 'POST',
    path: '/api/v1/auth/refresh',
    authRequired: false,
    headers: {
      'Content-Type': 'application/json'
    },
    body: {
      refresh_token: '{{refresh_token}}'
    },
    summary: 'Rotação estrita de uso único (Single-Use Token Rotation).'
  },
  {
    id: 'a07-logout',
    code: 'A07',
    category: 'Autenticação & Sessão B2B',
    name: 'Logout & Denylist Redis (/api/v1/auth/logout)',
    method: 'POST',
    path: '/api/v1/auth/logout',
    authRequired: true,
    headers: {
      Authorization: 'Bearer {{token}}'
    },
    body: null,
    summary: 'Encerra a família de sessões e grava o jti do token na denylist do Redis.'
  },
  {
    id: 'a08-impersonate',
    code: 'A08',
    category: 'Autenticação & Sessão B2B',
    name: 'Impersonation (/api/v1/auth/impersonate)',
    method: 'POST',
    path: '/api/v1/auth/impersonate',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      target_user_id: '{{userId}}',
      reason: 'Suporte de emergência - Ticket SUP-2026-99'
    },
    summary: 'Emite token temporário sob supervisão de suporte com claim act.'
  },

  {
    id: 'a14-me',
    code: 'A14',
    category: 'Autenticação & Sessão B2B',
    name: 'Inspecionar Identidade (/api/v1/auth/me)',
    method: 'GET',
    path: '/api/v1/auth/me',
    authRequired: true,
    headers: {
      Authorization: 'Bearer {{token}}'
    },
    body: null,
    summary: 'Devolve o contexto ativo do token (tenant, escopo, papéis, permissões) sem decodificar o JWT no cliente.'
  },
  {
    id: 'a17-service-token',
    code: 'A17',
    category: 'Autenticação & Sessão B2B',
    name: 'Token de Serviço M2M (/api/v1/auth/token)',
    method: 'POST',
    path: '/api/v1/auth/token',
    authRequired: false,
    headers: {
      'Content-Type': 'application/json'
    },
    body: {
      grant_type: 'client_credentials',
      client_id: '{{client_id}}',
      client_secret: '{{client_secret}}'
    },
    summary: 'Client Credentials (RFC 6749 §4.4): emite JWT RS256 para um serviço, com token_use=service e sem refresh token.'
  },
  {
    id: 'a18-create-user',
    code: 'A18',
    category: 'Governança de Organizações',
    name: 'Cadastrar Usuário (/api/v1/tenants/{id}/users)',
    method: 'POST',
    path: '/api/v1/tenants/{{tenantId}}/users',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      email: '{{testEmail}}',
      name: 'Usuário de Teste',
      credential_mode: 'TEMPORARY_PASSWORD',
      role_ids: ['{{roleId}}'],
      is_owner: false,
      can_view_group: false
    },
    summary: 'Cria a conta e o vínculo ao tenant (exige usuario:criar ou PLATFORM_ADMIN). Devolve a senha temporária uma única vez; o primeiro login dá 403 ERR-AUTH-011 até a troca (A19).'
  },
  {
    id: 'a19-change-password',
    code: 'A19',
    category: 'Autenticação & Sessão B2B',
    name: 'Trocar Senha Temporária (/api/v1/auth/change-password)',
    method: 'POST',
    path: '/api/v1/auth/change-password',
    authRequired: false,
    headers: {
      'Content-Type': 'application/json'
    },
    body: {
      email: '{{email}}',
      current_password: '{{password}}',
      new_password: ''
    },
    summary: 'Rota anônima. Troca a senha temporária por uma definitiva (204 sem corpo) e revoga as sessões da pessoa. Senha atual errada conta no bloqueio de 5 tentativas.'
  },
  {
    id: 'a20-reissue-temporary-password',
    code: 'A20',
    category: 'Governança de Organizações',
    name: 'Reemitir Senha Temporária (/api/v1/tenants/{id}/users/{user_id}/temporary-password)',
    method: 'POST',
    path: '/api/v1/tenants/{{tenantId}}/users/{{userId}}/temporary-password',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {},
    summary: 'Troque o user_id do caminho pelo devolvido na A18. Reemite a senha de quem ainda não trocou (a anterior deixa de valer). 403 ERR-CTX-007 se o alvo já trocou a senha, está suspenso, ou tem vínculo em outro grupo.'
  },
  {
    id: 'a21-create-economic-group',
    requiredScope: 'PLATFORM_ADMIN',
    code: 'A21',
    category: 'Governança de Organizações',
    name: 'Criar Grupo Econômico (/api/v1/economic-groups)',
    method: 'POST',
    path: '/api/v1/economic-groups',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      name: 'Grupo de Teste {{suffix}}'
    },
    summary: 'Só PLATFORM_ADMIN (use o token do admin da plataforma). Cria o grupo e devolve o group_id para a criação de tenants (A09). Nome repetido: 409 ERR-CTX-005. Não publica evento.'
  },
  {
    id: 'a22-create-platform-user',
    requiredScope: 'PLATFORM_ADMIN',
    code: 'A22',
    category: 'Governança de Organizações',
    name: 'Criar Conta da Plataforma (/api/v1/platform/users)',
    method: 'POST',
    path: '/api/v1/platform/users',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      email: '{{testEmail}}',
      name: 'Suporte da Plataforma',
      platform_role: 'SUPPORT_AGENT'
    },
    summary: 'Só PLATFORM_ADMIN. Cria uma conta PLATFORM_ADMIN ou SUPPORT_AGENT, sem tenant, com senha temporária devolvida uma única vez (troca pelo A19). E-mail repetido: 409 ERR-CTX-005. Não publica evento.'
  },
  {
    id: 'a23-reissue-platform-user-password',
    requiredScope: 'PLATFORM_ADMIN',
    code: 'A23',
    category: 'Governança de Organizações',
    name: 'Reemitir Senha da Conta da Plataforma (/api/v1/platform/users/{user_id}/temporary-password)',
    method: 'POST',
    path: '/api/v1/platform/users/{{userId}}/temporary-password',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {},
    summary: 'Troque o user_id do caminho pelo devolvido na A22. Só PLATFORM_ADMIN; reemite a senha de conta da plataforma que ainda não trocou a senha (a anterior deixa de valer). 404 ERR-CTX-008 se a conta não existe ou tem vínculo a tenant; 403 ERR-CTX-007 se já trocou a senha ou está suspensa.'
  },
  // --- GOVERNANÇA DE TENANTS & MEMBROS ---
  {
    id: 'a09-create-tenant',
    code: 'A09',
    category: 'Governança de Organizações',
    name: 'Criar Organização (/api/v1/tenants)',
    method: 'POST',
    path: '/api/v1/tenants',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      group_id: '{{groupId}}',
      cnpj: '{{cnpj}}',
      legal_name: 'Empresa de Teste {{suffix}}',
      branch_type: 'BRANCH',
      geo_lat: -16.686891,
      geo_lng: -49.264789,
      scopes: ['BUYER', 'SUPPLIER']
    },
    summary: 'Registra uma nova filial sob o grupo econômico e dispara evento Kafka.'
  },
  {
    id: 'a10-tenant-status',
    code: 'A10',
    category: 'Governança de Organizações',
    name: 'Suspender Tenant (/api/v1/tenants/{id}/status)',
    method: 'PATCH',
    path: '/api/v1/tenants/{{tenantId}}/status',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      status: 'SUSPENDED',
      reason: 'Auditoria fiscal preventiva conforme procedimento interno nº 402/2026.'
    },
    summary: 'Altera o status da organização. Se suspenso, invalida sessões na denylist Redis.'
  },
  {
    id: 'a11-add-member',
    code: 'A11',
    category: 'Governança de Organizações',
    name: 'Vincular Membro (/api/v1/tenants/{id}/members)',
    method: 'POST',
    path: '/api/v1/tenants/{{tenantId}}/members',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      user_id: '{{userId}}',
      roles: ['{{roleId}}'],
      is_owner: false,
      can_view_group: true
    },
    summary: 'Associa um usuário a um tenant com papéis específicos e flag de visão de grupo.'
  },

  // --- GOVERNANÇA DE USUÁRIOS ---
  {
    id: 'a12-user-status',
    code: 'A12',
    category: 'Governança de Usuários',
    name: 'Suspender Usuário (/api/v1/users/{id}/status)',
    method: 'PATCH',
    path: '/api/v1/users/{{userId}}/status',
    authRequired: true,
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'Bearer {{token}}'
    },
    body: {
      status: 'SUSPENDED',
      reason: 'Revogação preventiva de acessos por desligamento funcional.'
    },
    summary: 'Suspende conta e coloca user_id na denylist Redis, desconectando em tempo real.'
  },

  {
    id: 'a24-password-reset-request',
    code: 'A24',
    category: 'Primeiro acesso e recuperação',
    recovery: true,
    name: 'Recuperação: pedir código (/api/v1/auth/password-reset/request)',
    method: 'POST',
    path: '/api/v1/auth/password-reset/request',
    authRequired: false,
    headers: { 'Content-Type': 'application/json' },
    body: { email: '{{email}}' },
    summary: 'Interruptor de recuperação. 202 com a mesma resposta para qualquer e-mail.'
  },
  {
    id: 'a25-password-reset-confirm',
    code: 'A25',
    category: 'Primeiro acesso e recuperação',
    recovery: true,
    name: 'Recuperação: redefinir com código (/api/v1/auth/password-reset/confirm)',
    method: 'POST',
    path: '/api/v1/auth/password-reset/confirm',
    authRequired: false,
    headers: { 'Content-Type': 'application/json' },
    body: { email: '{{email}}', code: '', new_password: '' },
    summary: 'Interruptor de recuperação. 204 sem corpo. Código em XXXX-XXXX ou sem hífen.'
  },

  // --- MICROSSERVIÇO SIMULADO ---
  {
    id: 'a13-produtos-mock',
    code: 'A13',
    category: 'Microsserviço Simulado',
    name: 'Simulador: Listar Produtos (/api/v1/produtos)',
    method: 'GET',
    path: '/api/v1/produtos',
    authRequired: true,
    headers: {
      Authorization: 'Bearer {{token}}'
    },
    body: null,
    summary: 'Valida como microsserviços de domínio recebem o token e aplicam escopo SUPPLIER.'
  }
];

export const ADMIN_ACTION_IDS = ['a21-create-economic-group', 'a22-create-platform-user', 'a23-reissue-platform-user-password', 'a09-create-tenant', 'a18-create-user', 'a11-add-member', 'a20-reissue-temporary-password', 'a10-tenant-status', 'a12-user-status'];

export function getEndpointById(id) {
  return ENDPOINT_CATALOG.find((e) => e.id === id);
}
