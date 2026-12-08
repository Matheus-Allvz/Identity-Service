/**
 * Ponto único de configuração do playground (AC-001.3).
 * Troque aqui o endereço do ambiente AWS quando a infraestrutura confirmar o oficial.
 * Nenhuma credencial entra neste arquivo.
 */

export const AWS_BASE_URL = 'https://portal-b2b-integracao-alb-846612406.us-east-2.elb.amazonaws.com';

/** Interruptor da recuperação de senha (EP-24/EP-25). Desligado por padrão (AC-008.1). */
export const PASSWORD_RECOVERY_DEFAULT = false;

/** Domínio em que a página é publicada; nele a AWS é chamada pelo repasse do Caddy (sem CORS). */
export const PAGES_HOST = 'pages-identity.matheus-alves.dev';
export const AWS_PROXY_PATH = '/aws-api';

/**
 * Base do ambiente AWS: pelo repasse (/aws-api, mesma origem, sem CORS e sem aviso de
 * certificado) quando a página é servida em PAGES_HOST; senão, a URL direta do balanceador.
 */
export function resolveAwsBase(loc = globalThis.location) {
  if (loc && loc.hostname === PAGES_HOST) return `${loc.origin}${AWS_PROXY_PATH}`;
  return AWS_BASE_URL;
}

export function isAwsProxied(loc = globalThis.location) {
  return resolveAwsBase(loc) !== AWS_BASE_URL;
}
