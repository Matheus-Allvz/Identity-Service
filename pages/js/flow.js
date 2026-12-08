/**
 * Lógica pura do fluxo guiado, das opções de teste e da recuperação de senha.
 * Sem DOM, para rodar em Node (pages/tests).
 */

export const FIRST_ACCESS_CODE = 'ERR-AUTH-011';

/** AC-005.1 */
export function isFirstAccessRequired(res) {
  return !!res && res.status === 403 && res.data?.code === FIRST_ACCESS_CODE;
}

/** AC-005.6: 401 no login pode ser senha temporária vencida. */
export function describeLoginFailure(res) {
  if (isFirstAccessRequired(res)) {
    return 'Primeiro acesso: a senha é temporária e precisa ser trocada antes do login.';
  }
  if (res?.status === 401) {
    return 'Login recusado (401). Confira e-mail e senha. Se a senha temporária passou das 72 h, peça ao administrador uma nova reemissão.';
  }
  return `Falha no login: ${res?.data?.code || res?.statusText || res?.status}`;
}

/** AC-005.3: sem Authorization. */
export function buildChangePasswordRequest({ email, currentPassword, newPassword }) {
  return {
    method: 'POST',
    path: '/api/v1/auth/change-password',
    headers: { 'Content-Type': 'application/json' },
    body: { email, current_password: currentPassword, new_password: newPassword }
  };
}

/** Política de senha do serviço: 12 a 128, maiúscula, minúscula, dígito e especial, diferente da atual. */
export function checkPasswordPolicy(pw, current = '') {
  const rules = [
    ['12 a 128 caracteres', typeof pw === 'string' && pw.length >= 12 && pw.length <= 128],
    ['uma letra maiúscula', /[A-Z]/.test(pw || '')],
    ['uma letra minúscula', /[a-z]/.test(pw || '')],
    ['um dígito', /\d/.test(pw || '')],
    ['um caractere especial', /[^A-Za-z0-9]/.test(pw || '')],
    ['diferente da senha atual', !!pw && pw !== current]
  ];
  return { ok: rules.every((r) => r[1]), rules: rules.map(([label, ok]) => ({ label, ok })) };
}

/** AC-004.3: resumo do token (tipo, validade, empresa e escopo). */
export function summarizeClaims(payload, nowSec = Math.floor(Date.now() / 1000)) {
  if (!payload) return null;
  const hasContext = !!payload.active_scope && payload.view_mode !== 'NONE';
  return {
    kind: hasContext ? 'com contexto' : 'pré-contexto',
    expiresInSec: payload.exp ? payload.exp - nowSec : null,
    company: payload.tenant_id || payload.active_tenant_id || payload.tid || null,
    scope: payload.active_scope || null
  };
}

/** AC-004.7: refresh anterior consumido. */
export function applyRefresh(session, newTokens) {
  return {
    ...session,
    consumedRefreshTokens: session.refreshToken
      ? [...(session.consumedRefreshTokens || []), session.refreshToken]
      : session.consumedRefreshTokens || [],
    accessToken: newTokens.access_token,
    refreshToken: newTokens.refresh_token || session.refreshToken
  };
}

/** AC-007.5: esperado quando status (e código, se houver) batem. */
export function classifyExpected(res, expected) {
  const statusOk = res?.status === expected.status;
  const codeOk = !expected.code || res?.data?.code === expected.code;
  return statusOk && codeOk ? 'esperado' : 'inesperado';
}

export const EXPECTED_ERRORS = {
  wrongPassword: { status: 401, code: 'ERR-AUTH-001' },
  noToken: { status: 401, code: 'ERR-AUTH-002' },
  wrongScope: { status: 403 },
  revokedToken: { status: 401 }
};

/** AC-006.4: guarda ids devolvidos para preencher as próximas ações. */
export function collectIds(data, store) {
  if (!data || typeof data !== 'object') return store;
  const map = { group_id: 'groupId', id: null, user_id: 'userId', tenant_id: 'tenantId' };
  for (const [k, target] of Object.entries(map)) {
    if (data[k] && target) store[target] = data[k];
  }
  return store;
}

/** AC-006.5: nunca devolve a senha temporária para guardar; só remove do que vai ao armazenamento. */
export function stripTemporaryPassword(data) {
  if (!data || typeof data !== 'object') return data;
  const { temporary_password, ...rest } = data;
  return rest;
}

/** AC-006.6 */
export function missingScope(requiredScope, activeScope) {
  if (!requiredScope) return null;
  return activeScope === requiredScope ? null : requiredScope;
}

/** AC-006.7: CNPJ de teste válido. */
export function generateCnpj(rand = Math.random) {
  const d = Array.from({ length: 8 }, () => Math.floor(rand() * 10)).concat([0, 0, 0, 1]);
  const calc = (base) => {
    const w = base.length === 12 ? [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2] : [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
    const sum = base.reduce((a, n, i) => a + n * w[i], 0);
    const r = sum % 11;
    return r < 2 ? 0 : 11 - r;
  };
  const d1 = calc(d);
  const d2 = calc([...d, d1]);
  return [...d, d1, d2].join('');
}

export function generateTestEmail(prefix = 'teste', rand = Math.random) {
  return `${prefix}.${Math.floor(rand() * 1e9).toString(36)}@teste.invalid`;
}

/** AC-008.6 */
export function normalizeResetCode(input) {
  const raw = String(input || '').replace(/[\s-]/g, '').toUpperCase();
  return raw.length === 8 ? `${raw.slice(0, 4)}-${raw.slice(4)}` : raw;
}
export function isValidResetCode(input) {
  return /^[A-Z0-9]{4}-[A-Z0-9]{4}$/.test(normalizeResetCode(input));
}

/** AC-008.3 a AC-008.5 */
export function describeRecoveryResponse(step, res) {
  if (res?.status === 404 || res?.status === 405) {
    return { kind: 'unavailable', text: 'A recuperação de senha ainda não está publicada neste ambiente.' };
  }
  if (step === 'request' && res?.status === 202) {
    return { kind: 'ok', text: 'A resposta é a mesma para qualquer e-mail. Olhe a caixa de entrada pelo código.' };
  }
  if (step === 'confirm' && res?.status === 204) {
    return { kind: 'ok', text: 'Senha redefinida. Refaça o login com a senha nova.' };
  }
  return { kind: 'error', text: `${res?.status} ${res?.data?.code || ''} ${res?.data?.detail || res?.statusText || ''}`.trim() };
}


// --- Marcadores {{...}} do catálogo e do console (C-076) ---

/** Todos os marcadores que o playground sabe preencher, por origem. */
export const PLACEHOLDERS = {
  credentials: ['email', 'password', 'client_id', 'client_secret'],
  session: ['token', 'access_token', 'refresh_token'],
  ids: ['tenantId', 'userId', 'groupId', 'roleId'],
  generated: ['cnpj', 'suffix', 'testEmail']
};
export const KNOWN_PLACEHOLDERS = Object.values(PLACEHOLDERS).flat();

/** O que a pessoa precisa fazer quando um marcador está sem valor. */
export const MISSING_HELP = {
  email: 'preencha o e-mail em Credenciais',
  'password': 'preencha a senha em Credenciais',
  client_id: 'preencha o client_id em Credenciais (conta de serviço)',
  client_secret: 'preencha o client_secret em Credenciais (conta de serviço)',
  token: 'faça login primeiro (etapa "Login" do fluxo guiado ou botão Entrar)',
  access_token: 'faça login primeiro (etapa "Login" do fluxo guiado ou botão Entrar)',
  refresh_token: 'faça login primeiro: o refresh_token vem do login (ou do refresh anterior)',
  tenantId: 'ative um contexto (empresa) ou crie a empresa antes (A09)',
  userId: 'crie o usuário antes (A18 ou A22) ou escreva o id no caminho',
  groupId: 'crie o grupo antes (A21) ou escreva o group_id no corpo',
  roleId: 'escreva no corpo o id do papel (vem do catálogo de papéis do ambiente)'
};

/** Marcadores {{x}} presentes num texto (sem repetir). */
export function findPlaceholders(text) {
  return [...new Set([...String(text ?? '').matchAll(/\{\{(\w+)\}\}/g)].map((m) => m[1]))];
}

/**
 * Troca {{chave}} por values[chave]. Devolve também os marcadores que ficaram sem valor
 * (vazios, ausentes ou desconhecidos): quem chama NÃO deve enviar a requisição nesse caso.
 */
export function resolvePlaceholders(text, values, sensitive = ['password', 'client_secret']) {
  const missing = [];
  const out = String(text ?? '').replace(/\{\{(\w+)\}\}/g, (m, k) => {
    const v = values[k];
    if (v === undefined || v === null || v === '') {
      if (!missing.includes(k)) missing.push(k);
      return m;
    }
    const s = String(v);
    return sensitive.includes(k) || /["\\]/.test(s) ? JSON.stringify(s).slice(1, -1) : s;
  });
  return { text: out, missing };
}

export function describeMissing(missing) {
  return `Faltam dados para enviar: ${missing.map((k) => `${k} (${MISSING_HELP[k] || 'marcador desconhecido'})`).join('; ')}.`;
}

/** Ação indisponível no ambiente (ex.: openapi.json não passa pelo gateway da AWS). */
export function isUnavailableIn(action, envId) {
  return !!action.unavailableEnvs && action.unavailableEnvs.includes(envId);
}

/** AC-008.1 (recuperação atrás de interruptor) e ações indisponíveis no ambiente. */
export function visibleCatalog(catalog, recoveryOn) {
  return catalog.filter((a) => !a.recovery || recoveryOn);
}

/** Authorization só em rota que exige token (o refresh, o login e a troca de senha são anônimos). */
export function authHeaderFor(endpoint, token) {
  return endpoint?.authRequired && token ? `Bearer ${token}` : '';
}
