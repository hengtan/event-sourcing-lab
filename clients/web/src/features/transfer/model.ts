export interface TransferView {
  transferId: string;
  status: string;
  failureReason?: string | null;
  history: string[];
}

const finalStatuses = ["Completed", "Compensated", "NeedsAttention"];

export const isFinal = (transfer: TransferView): boolean => finalStatuses.includes(transfer.status);

export const stepOrder = [
  { name: "debit-source", label: "Debitar a origem" },
  { name: "credit-destination", label: "Creditar o destino" },
  { name: "notify-participants", label: "Avisar as partes" },
] as const;

export type StepState = "waiting" | "done" | "failed" | "compensated";

export interface StepView {
  name: string;
  label: string;
  state: StepState;
  wasDone: boolean;
}

export function stepsFrom(history: readonly string[]): StepView[] {
  return stepOrder.map(({ name, label }) => {
    const events = history.filter((h) => h.startsWith(`${name}:`)).map((h) => h.slice(name.length + 1));
    const last = events[events.length - 1];
    const state: StepState = last === "done" || last === "failed" || last === "compensated" ? last : "waiting";
    return { name, label, state, wasDone: events.includes("done") };
  });
}

export const stateLabel: Record<StepState, string> = {
  waiting: "Aguardando",
  done: "Feito",
  failed: "Falhou",
  compensated: "Desfeito",
};

export function headline(status: string): string {
  switch (status) {
    case "Completed":
      return "Transferência concluída";
    case "Compensated":
      return "Transferência desfeita";
    case "NeedsAttention":
      return "Precisa de atenção";
    case "Compensating":
      return "Desfazendo";
    default:
      return "Em andamento";
  }
}

export function outcome(status: string): string {
  switch (status) {
    case "Completed":
      return "O dinheiro saiu da origem e chegou ao destino.";
    case "Compensated":
      return "Uma etapa falhou, e a saga desfez o que já tinha feito. O valor voltou para a origem.";
    case "NeedsAttention":
      return "Uma etapa não pôde ser desfeita sozinha. Alguém precisa olhar esta transferência.";
    case "Compensating":
      return "Uma etapa falhou e a saga está devolvendo o que já fez.";
    default:
      return "A saga está executando as etapas, uma por vez.";
  }
}

export function failureText(reason: string | null | undefined): string | undefined {
  if (!reason) return undefined;
  if (/not found/i.test(reason)) return "Uma das contas não existe.";
  if (/insufficient|funds/i.test(reason)) return "Saldo insuficiente na conta de origem.";
  return "Uma etapa não pôde ser concluída.";
}
