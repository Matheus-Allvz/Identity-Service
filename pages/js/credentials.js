/**
 * Credenciais digitadas pela pessoa (AC-009.2 a AC-009.5, AC-009.7).
 * Nada é fixo no código. "Lembrar nesta aba" usa só o sessionStorage.
 */

const KEY = 'id_credentials';

let memory = { email: '', password: '', clientId: '', clientSecret: '' };

export function getCredentials() {
  return { ...memory };
}

export function setCredentials(partial) {
  memory = { ...memory, ...partial };
  return getCredentials();
}

/** Guarda no sessionStorage só se `remember` for verdadeiro; senão apaga (AC-009.3, AC-009.4). */
export function persistCredentials(remember, storage = globalThis.sessionStorage) {
  try {
    if (remember) {
      storage.setItem(KEY, JSON.stringify({ ...memory }));
    } else {
      storage.removeItem(KEY);
    }
  } catch (_) {}
}

export function loadCredentials(storage = globalThis.sessionStorage) {
  try {
    const raw = storage.getItem(KEY);
    if (!raw) return null;
    const data = JSON.parse(raw);
    memory = { ...memory, ...data };
    return getCredentials();
  } catch (_) {
    return null;
  }
}

/** Apaga memória e armazenamento (AC-009.5). */
export function clearCredentials(storage = globalThis.sessionStorage) {
  memory = { email: '', password: '', clientId: '', clientSecret: '' };
  try {
    storage.removeItem(KEY);
  } catch (_) {}
}

/** Troca {{email}}, {{password}}, {{client_id}}, {{client_secret}} pelos campos preenchidos. */
export function fillCredentialPlaceholders(value) {
  const map = {
    '{{email}}': memory.email,
    '{{password}}': memory.password,
    '{{client_id}}': memory.clientId,
    '{{client_secret}}': memory.clientSecret
  };
  if (typeof value === 'string') {
    return Object.prototype.hasOwnProperty.call(map, value) ? map[value] : value;
  }
  if (Array.isArray(value)) return value.map(fillCredentialPlaceholders);
  if (value && typeof value === 'object') {
    return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, fillCredentialPlaceholders(v)]));
  }
  return value;
}

const SECRET_KEYS = /^(password|current_password|new_password|client_secret|refresh_token|access_token|temporary_password|code)$/i;

/** Mascara senhas e tokens de um objeto (AC-009.6). */
export function maskSecrets(value) {
  if (Array.isArray(value)) return value.map(maskSecrets);
  if (value && typeof value === 'object') {
    return Object.fromEntries(
      Object.entries(value).map(([k, v]) => [k, SECRET_KEYS.test(k) && typeof v === 'string' && v ? '***' : maskSecrets(v)])
    );
  }
  return value;
}

/** Mascara tokens Bearer em valores de cabeçalho. */
export function maskHeaderValue(name, value) {
  if (/^authorization$/i.test(name) && typeof value === 'string') {
    return value.replace(/^(Bearer\s+).+$/i, '$1***');
  }
  return value;
}

/** Senha deliberadamente errada, gerada na hora (nunca uma credencial real). */
export function wrongPassword(tag = '') {
  return `Errada-${Date.now().toString(36)}${tag}-Xx9!`;
}
