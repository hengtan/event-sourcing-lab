---
title: Novidades
lead: As mudanças relevantes por data e módulo, e as lacunas conhecidas que ainda não foram iniciadas.
sources:
  - docs/ROADMAP-PRODUTO.md
  - docs/ROADMAP.md
  - README.md
---
## 2026-12-13 | ledger | Reservas de fundos que expiram sozinhas

Uma reserva separa dinheiro da carteira até um prazo e pode ser capturada toda ou em parte antes dele, ou liberada. Depois do prazo um worker devolve o dinheiro a partir de uma agenda guardada no Postgres, então a expiração sobrevive a um reinício e é dividida entre as réplicas. Captura e expiração correndo sobre a mesma reserva têm exatamente um vencedor. Isso roda nos testes contra EventStoreDB e Postgres reais; não está implantado na demo.

Leia o [módulo Razão](area:ledger).

## 2026-12-13 | ledger | Uma célula própria para um tenant grande

Os lançamentos do razão podem ser divididos em células, cada uma um banco ou schema Postgres próprio, com pool e bulkhead de escrita próprios. Com uma célula travada, os tenants das outras continuam escrevendo. Um tenant só muda de célula depois que os dois lados dão o mesmo checksum e balancete zero; uma diferença aborta e o deixa onde estava. Isso roda nos testes contra um Postgres real; a demo mantém uma célula só.

Leia o [módulo Razão](area:ledger).

## 2026-12-13 | platform | O desenho para Azure compila no CI

Cada push compila o arquivo Bicep e roda o linter, com todas as regras como erro, menos a idade da versão de API. A primeira compilação achou um erro que teria barrado qualquer implantação. O desenho segue não implantado: sem uma assinatura do Azure, não há what-if.

Leia o [escopo e os limites](step:9).

## 2026-12-13 | fakebank | Um provedor de banco por tenant

Cada tenant pode ser roteado para o seu próprio banco, com cliente, timeout, retry, disjuntor e bulkhead próprios. Um tenant sem rota é recusado antes de reter qualquer dinheiro. Um segundo protocolo e o seu adaptador provam que um banco novo é configuração mais um adaptador. Isso roda nos testes; a demo mantém um banco só.

Leia o [módulo FakeBank](area:fakebank).

## 2026-12-11 | platform | Demo ao vivo e documentação no ar

O console, os serviços e esta documentação rodam num único servidor. A demo tem dados sintéticos e é zerada de tempos em tempos.

:::note Dados de demonstração
As contas e os movimentos da demo são gerados. Nada nela é dinheiro real nem cliente real.
:::

Leia o [escopo e os limites](step:9).

## 2026-12-11 | bff | As sessões do console passam para o BFF

O navegador deixa de guardar um token. Os tokens ficam cifrados no servidor e o navegador tem um cookie opaco, com um cabeçalho CSRF e a checagem de origem nas requisições que alteram estado.

Leia o [módulo BFF](area:bff).

## 2026-12-11 | identity | Confirmação de e-mail

O cadastro agora exige confirmação. Foram acrescentados os endpoints de confirmar e reenviar, a entrega em fila e as telas do console. O token viaja no fragmento da URL.

Leia o [módulo Identidade](area:identity).

## 2026-12-10 | platform | Entrega e operação

Os alertas de queima do SLO chegam ao Alertmanager, e a pilha roda num Kubernetes local (k3s) com segurança restrita de pods e políticas de rede.

:::note Não implantado
Um desenho para Azure foi escrito, mas nunca foi compilado nem implantado.
:::

Leia o [passo de confiabilidade](step:6).

## 2026-12-10 | agent-tools | Regras e ferramentas somente leitura para agentes de IA

Foram acrescentados o `AGENTS.md`, as regras de revisão e uma varredura de segredos, com um servidor MCP somente leitura que tem tokens com escopo e um registro de auditoria encadeado por hash.

Leia o [módulo AgentTools](area:agent-tools).

## 2026-12-10 | ledger | Simulação da rede de cartão

Autorização, compensação, liquidação e estorno, com captura acima do autorizado e compensações estacionadas, conferidos contra o razão.

Leia o [módulo Razão](area:ledger).

## 2026-12-10 | fakebank | FakeBank com caos de semente fixa

Um banco simulado com falhas de semente fixa, webhooks assinados, saques, retry com recuo e disjuntor.

Leia o [módulo FakeBank](area:fakebank).

## 2026-12-10 | ledger | Razão em partidas dobradas no Postgres

Lançamentos balanceados, depósitos a prazo, pagamentos de cartão como máquinas de estado e conciliação contra os extratos do banco.

Leia o [caminho do dinheiro](step:3).

## 2026-12-10 | identity | Multi-tenancy de ponta a ponta

O tenant agora viaja do token até a conta do razão. O Keycloak é aceito ao lado do emissor do próprio lab.

Leia o [passo de tenants e porta do banco](step:5).

## 2026-12-09 | accounts | As primeiras fases

Contas como streams de eventos, transferências orquestradas, checkout por coreografia, e o outbox e o inbox entre serviços.

Leia o [sistema num relance](step:2).

## planned | platform | Adaptadores de provedores contra os sandboxes

Os adaptadores de open banking e de pagamento foram feitos contra contratos documentados. Rodá-los contra sandboxes exige chaves que ainda não foram configuradas.

## planned | agent-tools | Revogação e limite de taxa para agentes

Os tokens de agente duram no máximo 60 minutos e não podem ser revogados antes. Não há limite de taxa para agentes. Nenhum dos dois foi iniciado.

## planned | platform | Carga em mais de um nó

A única execução de carga local usou um nó de cada serviço. A capacidade em vários nós não foi medida.
