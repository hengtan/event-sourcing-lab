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
links:
  - FakeBank | area:fakebank
  - Decisão: uma porta para o banco | decision:bank-port
---
Cada banco parceiro é um tenant, com moeda, fuso horário e idioma próprios. O tenant é lido do token e levado por todo comando, evento, linha do modelo de leitura e conta do razão.

Dado de outro tenant responde 404, igual ao de um dado que não existe, então adivinhar um id não confirma nada.

O catálogo de tenants também é uma porta. Um token de tenant que o catálogo não conhece, ou de tenant desligado, é recusado pelo razão em toda rota, e um lançamento só entra numa moeda que o tenant permite.

O dinheiro sai pela porta `IBankingProvider`. Cada tenant pode ser roteado por configuração para o seu próprio provedor de banco, com cliente, timeout, retry, disjuntor e bulkhead próprios, então um banco com falha num tenant não para os outros. Um tenant sem rota não tem banco: o saque é recusado antes de reter qualquer dinheiro, nunca enviado ao banco de outro tenant. Dois adaptadores com protocolos diferentes rodam contra o FakeBank, um simulador com falhas programáveis. A demo continua com um banco só para todos os tenants, e o isolamento físico por tenant não está construído.
