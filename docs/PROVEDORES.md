# Provedores externos: KYC, Open Banking e pagamentos

Três portas em `Lab.Providers`, cada uma com um provedor falso que roda sempre, um adaptador para o sandbox de verdade, e uma suíte de contrato que vale para os dois.

| Porta | Falso (sempre roda) | Adaptador real | Sandbox |
|---|---|---|---|
| `IVerificationProvider` (KYC e KYB) | `FakeVerificationProvider` | nenhum | não existe: não há conta num provedor de identidade |
| `IAccountAggregator` (Open Banking) | `FakeAggregator`, no formato do Plaid | `PlaidAggregator` | opcional, `PLAID_CLIENT_ID` e `PLAID_SECRET` |
| `IPaymentProcessor` (cartões) | `FakePaymentProcessor`, no formato do Stripe | `StripePaymentProcessor` | opcional, `STRIPE_TEST_SECRET_KEY` (só `sk_test_`) |

## Onboarding como máquina de estado

`Onboarding` é um registro puro. As regras que o provedor não decide ficam aqui:

```
Draft ──submit──> UnderReview ──approved──> Approved ──activate──> Active
                      │  ▲
              needs_info  └─ info provided
                      ▼
                  NeedsInfo        UnderReview ──rejected──> Rejected (final)
```

- **Nada abre conta antes da aprovação.** `Activate` só passa de `Approved`.
- **Rejeição é final.** Uma aprovação que chega depois é registrada como ignorada, não reabre nada.
- **Evento atrasado não volta o estado.** Um `NeedsInfo` que chega depois de `Approved` é guardado no histórico e não muda o estado.
- **O mesmo evento aplicado duas vezes não muda nada**, por id de evento.
- **Empresa exige ao menos um beneficiário final** (KYB).
- **Webhook assinado**, com o mesmo esquema do banco (`t=...,v1=...`, HMAC-SHA256 sobre `{t}.{corpo}`, 5 minutos de tolerância, vários `v1` durante a rotação). A assinatura é checada antes de ler o corpo.

O provedor falso decide pelo final do documento: `000` rejeita, `111` pede comprovante de endereço, `222` fica pendente até alguém decidir, `333` pede os beneficiários (só empresa), o resto aprova.

## Como se prova

1. **Contrato por porta**, escrito uma vez. Agregação: 5 verificações (token de link, token público de uso único, contas em unidades menores com moeda, sincronização por cursor sem repetir transação, token inválido recusado). Pagamento: 5 verificações (cobrança ecoa o pedido, mesma referência devolve o mesmo pagamento, cartão recusado vira falha com código, mesma referência com outro valor é recusada, estorno idempotente e limitado ao valor pago). Rodam no falso sempre e no sandbox quando há chave.
2. **Adaptadores contra respostas no formato documentado.** O Stripe: referência como `Idempotency-Key`, cartão recusado (402) vira pagamento falho, chave reutilizada (400 `idempotency_error`) vira recusa, 5xx e rede caída viram "indisponível". O Plaid: sinal invertido (o Plaid reporta saída como positivo), valores decimais convertidos para unidades menores, nova tentativa em `PRODUCT_NOT_READY`.
3. **Webhooks de pagamento**: assinatura válida, corpo alterado, segredo errado, cabeçalho ausente, timestamp velho, rotação de segredo, tipo de evento não tratado e corpo malformado com assinatura válida.
4. **Mutação**: quebrei de propósito a regra de estado final, a idempotência do falso, o sinal do Plaid e a checagem de assinatura. Cada uma fez teste falhar.
5. **Arquitetura**: `Lab.Providers` não conhece broker, banco, serviço nem framework web.

```bash
dotnet test tests/Unit/Lab.Providers.Tests                       # 43 passam, 10 pulados (sandbox)
PLAID_CLIENT_ID=... PLAID_SECRET=... dotnet test tests/Unit/Lab.Providers.Tests
STRIPE_TEST_SECRET_KEY=sk_test_... dotnet test tests/Unit/Lab.Providers.Tests
```

## O que não está provado

- **Os sandboxes nunca rodaram.** Os 10 testes de sandbox estão pulados por falta de chave. Os adaptadores do Plaid e do Stripe foram escritos da documentação pública e conferidos só contra respostas no formato documentado. Se o provedor mudou o formato ou se uma suposição minha estiver errada, isso só aparece no primeiro run com chave.
- **Nenhum provedor de KYC real.** O contrato de verificação existe só para o falso. Persona, Onfido e similares têm formatos e prazos próprios.
- **Sem API nem tela.** A máquina de estado e as portas são bibliotecas. Não há endpoint de onboarding, nem tela de revisão de KYC, nem persistência. O estado vive em memória dos testes.
- **Link do Plaid no navegador.** O fluxo real de login do banco do cliente (Plaid Link) é feito no front e não foi construído. O sandbox contorna isso criando o token público direto.
- **3-D Secure e ações do cliente.** `RequiresAction` existe no tipo, mas nenhum teste o exercita.
- **Webhook do Plaid** (atualização de transações) não foi implementado, só a sincronização por cursor.
- **Disputas, repasses e conciliação com o Stripe.**
