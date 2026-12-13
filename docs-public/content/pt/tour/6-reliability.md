---
title: Confiabilidade
short: Confiabilidade
lead: Repetir é seguro, a sobrecarga é explícita e a falha tem orçamento.
icon: rate-limiter
diagram: reliability-guardrails
sources:
  - docs/SLO.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/CARGA.md
  - docs/diagramas/fontes/reliability-guardrails.json
links:
  - Erros da API | area:accounts/errors
  - Decisão: alertas de queima do SLO | decision:slo
---
Toda escrita leva uma `Idempotency-Key`, então o cliente pode repetir uma chamada depois de um timeout e receber o mesmo resultado.

Cada chamador tem um limite de taxa: 600 chamadas em 60 segundos no total e 120 escritas em 60 segundos. Acima disso a resposta é 429 `rate_limited` com `Retry-After`. Além disso, na pilha local, Accounts e Transfers dão a cada tenant uma cota de escrita compartilhada por todos os chamadores e todas as réplicas, guardada no Redis (a demo pública não a liga): 3.000 escritas por minuto, a menos que o catálogo de tenants defina outro valor. Acima dela a resposta é 429 `tenant_quota_exceeded`, com o nome do tenant e a sua cota, e outro tenant não é afetado. Quando todas as vagas de escrita estão ocupadas, uma escrita nova espera no máximo um segundo e recebe 503.

Com o Redis fora do ar, a cota falha aberta: as escritas seguem, ainda limitadas pelo limite por chamador e pelas vagas de escrita, e uma métrica conta cada escrita decidida sem o Redis. A correção do dinheiro nunca dependeu do Redis, então uma queda do cache não para os pagamentos. Um serviço pode ser configurado para falhar fechado, com 503.

O SLO é 99,5% de disponibilidade e 95% das requisições abaixo de 500 ms em 30 dias. Os alertas disparam pela velocidade de queima: 14,4 vezes para a página rápida, 6 e 3 vezes para as mais lentas. Com o Redis fora do ar, as leituras caem para o MongoDB.
