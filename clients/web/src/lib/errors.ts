import { errorCode } from "@lab/api-client";

const phrases: Record<string, string> = {
  "account.insufficient_funds": "Saldo insuficiente para esta operação.",
  "account.invalid_amount": "Informe um valor maior que zero.",
  "account.invalid_currency": "Essa moeda não é aceita.",
  "account.invalid_id": "Esse identificador não é válido.",
  "account.same_account": "Origem e destino precisam ser contas diferentes.",
  "aggregate.not_found": "Não encontramos essa conta.",
  "aggregate.concurrency": "A conta mudou enquanto você operava. Tente de novo.",
  "projection.not_found": "A consulta ainda não chegou a essa conta. Aguarde um instante.",
  "card.merchant_required": "Informe o estabelecimento da compra.",
  "idempotency.in_progress": "Esta operação ainda está sendo processada.",
  "idempotency.key_reuse": "Esta chave já foi usada com outro pedido.",
  "spending.invalid_month": "Use o mês no formato AAAA-MM.",
};

const unreachable = "Não conseguimos falar com o serviço. Confira se o laboratório está no ar.";
const fallback = "Algo não saiu como esperado. Tente novamente.";

export function messageFor(error: unknown): string {
  const code = errorCode(error);
  if (code && phrases[code]) return phrases[code];
  return fallback;
}

export const unreachableMessage = unreachable;

export const explain = (error: unknown): string => (error instanceof TypeError ? unreachableMessage : messageFor(error));
