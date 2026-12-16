---
title: Tenants e a porta do banco
short: Tenants e a porta do banco
lead: O tenant vai do token até a conta do razão, e o dinheiro sai por uma única porta.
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
Cada banco parceiro é um tenant, com moeda, fuso horário e idioma próprios. O tenant é lido do token e acompanha todo comando, evento, linha do modelo de leitura e conta do razão.

Pedir um dado de outro tenant devolve 404, a mesma resposta de um dado que não existe. Ou seja, adivinhar um id não confirma nada. No razão, essa separação também mora no banco: com row level security, o Postgres só devolve as linhas do tenant que a transação declarou e recusa uma escrita para outro tenant, então uma consulta sem filtro não vaza nada.

O catálogo de tenants também é uma porta. O razão recusa, em toda rota, um token de tenant que o catálogo não conhece ou que está desligado, e só aceita lançamento numa moeda que o tenant permite.

O dinheiro sai pela porta `IBankingProvider`. Por configuração, cada tenant pode ir para o próprio provedor de banco, com cliente, timeout, retry, disjuntor e bulkhead próprios, de modo que um banco com problema num tenant não derruba os outros. Um tenant sem rota não tem banco: o saque é recusado antes de reter qualquer dinheiro e nunca vai para o banco de outro tenant. Dois adaptadores, com protocolos diferentes, rodam contra o FakeBank, um simulador com falhas programáveis. Na demo, porém, todos os tenants ainda usam um banco só.

Os lançamentos do razão também podem ter armazenamento dividido. Cada tenant fica numa célula, que é um banco ou schema Postgres com pool e bulkhead de escrita próprios. Assim, um tenant grande que trava a própria célula não segura os tenants das outras. Um tenant só muda de célula quando os dois lados somam o mesmo dinheiro, e até lá continua onde estava. O isolamento físico do resto dos dados não está construído: streams de conta, modelos de leitura e fila de operações seguem compartilhados, e a demo roda com uma célula só.
