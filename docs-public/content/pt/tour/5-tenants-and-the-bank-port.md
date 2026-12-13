---
title: Tenants e a porta do banco
short: Tenants e a porta do banco
lead: O tenant viaja do token até a conta do razão, e o dinheiro sai por uma única porta.
icon: bank
diagram: tenant-and-bank-port
sources:
  - docs/en/MULTITENANCY.md
  - docs/BANCO-SIMULADO.md
  - docs/PROVEDORES.md
  - docs/diagramas/fontes/tenant-and-bank-port.json
  - docs/en/LEDGER.md
links:
  - FakeBank | area:fakebank
  - Decisão: uma porta para o banco | decision:bank-port
  - Decisão: uma célula para o tenant grande | decision:ledger-cells
---
Cada banco parceiro é um tenant, com moeda, fuso horário e idioma próprios. O tenant é lido do token e levado por todo comando, evento, linha do modelo de leitura e conta do razão.

Dado de outro tenant responde 404, igual ao de um dado que não existe, então adivinhar um id não confirma nada.

O catálogo de tenants também é uma porta. Um token de tenant que o catálogo não conhece, ou de tenant desligado, é recusado pelo razão em toda rota, e um lançamento só entra numa moeda que o tenant permite.

O dinheiro sai pela porta `IBankingProvider`. Cada tenant pode ser roteado por configuração para o seu próprio provedor de banco, com cliente, timeout, retry, disjuntor e bulkhead próprios, então um banco com falha num tenant não para os outros. Um tenant sem rota não tem banco: o saque é recusado antes de reter qualquer dinheiro, nunca enviado ao banco de outro tenant. Dois adaptadores com protocolos diferentes rodam contra o FakeBank, um simulador com falhas programáveis. A demo continua com um banco só para todos os tenants.

O armazenamento também pode ser dividido, para os lançamentos do razão. Cada tenant fica numa célula, um banco ou schema Postgres com pool e bulkhead de escrita próprios, então um tenant grande que trava a célula dele não segura os tenants das outras. Um tenant só muda de célula quando os dois lados somam o mesmo dinheiro; até lá, fica onde estava. O isolamento físico do resto dos dados não está construído: streams de conta, modelos de leitura e fila de operações continuam compartilhados, e a demo roda com uma célula só.
