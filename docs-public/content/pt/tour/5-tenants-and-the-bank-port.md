---
title: Tenants e a porta do banco
short: Tenants e a porta do banco
lead: O tenant viaja do token até a conta do razão, e o dinheiro sai por uma única porta.
icon: bank
diagram: tenant-and-bank-port
sources:
  - docs/en/MULTITENANCY.md
  - docs/BANCO-SIMULADO.md
  - docs/diagramas/fontes/tenant-and-bank-port.json
links:
  - FakeBank | area:fakebank
  - Decisão: uma porta para o banco | decision:bank-port
---
Cada banco parceiro é um tenant, com moeda, fuso horário e idioma próprios. O tenant é lido do token e levado por todo comando, evento, linha do modelo de leitura e conta do razão.

Dado de outro tenant responde 404, igual ao de um dado que não existe, então adivinhar um id não confirma nada.

O dinheiro sai pela porta `IBankingProvider`. Hoje um adaptador HTTP fala com o FakeBank, um simulador com falhas programáveis. Escolher o adaptador por tenant não está construído.
