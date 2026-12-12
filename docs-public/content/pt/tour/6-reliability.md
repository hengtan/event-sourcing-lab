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

Cada chamador tem um limite de taxa: 600 chamadas em 60 segundos no total e 120 escritas em 60 segundos. Acima disso a resposta é 429 com `Retry-After`. Quando todas as vagas de escrita estão ocupadas, uma escrita nova espera no máximo um segundo e recebe 503.

O SLO é 99,5% de disponibilidade e 95% das requisições abaixo de 500 ms em 30 dias. Os alertas disparam pela velocidade de queima: 14,4 vezes para a página rápida, 6 e 3 vezes para as mais lentas. Com o Redis fora do ar, as leituras caem para o MongoDB.
