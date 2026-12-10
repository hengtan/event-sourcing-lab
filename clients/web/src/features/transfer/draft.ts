export interface TransferDraft {
  fromAccountId: string;
  toAccountId: string;
  amount: number;
  currency?: string;
  startedAt: string;
}

const MAX = 24;
const drafts = new Map<string, TransferDraft>();

export function rememberDraft(transferId: string, draft: TransferDraft): void {
  drafts.delete(transferId);
  drafts.set(transferId, draft);
  while (drafts.size > MAX) {
    const oldest = drafts.keys().next().value;
    if (oldest === undefined) break;
    drafts.delete(oldest);
  }
}

export const draftOf = (transferId: string): TransferDraft | undefined => drafts.get(transferId);
