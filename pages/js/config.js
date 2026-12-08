/**
 * Ponto único de configuração do playground (AC-001.3).
 * Troque aqui o endereço do ambiente AWS quando a infraestrutura confirmar o oficial.
 * Nenhuma credencial entra neste arquivo.
 */

export const AWS_BASE_URL = 'https://portal-b2b-integracao-alb-846612406.us-east-2.elb.amazonaws.com';

/** Interruptor da recuperação de senha (EP-24/EP-25). Desligado por padrão (AC-008.1). */
export const PASSWORD_RECOVERY_DEFAULT = false;
