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
  - docs/GATEWAY.md
links:
  - Erros da API | area:accounts/errors
  - Decisão: alertas de queima do SLO | decision:slo
---
Toda escrita leva uma `Idempotency-Key`, por isso o cliente pode repetir uma chamada depois de um timeout e receber o mesmo resultado. Isso vale mesmo quando o processo morre entre gravar o dinheiro e registrar a chave, porque o evento ou o agregado leva um id derivado da chave, e a repetição encontra o efeito da primeira tentativa em vez de aplicá-lo de novo. A chave pertence ao tenant e a quem a enviou, então a chave de outra pessoa nunca colide com a sua.

Cada chamador tem dois limites de taxa: 600 chamadas em 60 segundos no total e 120 escritas em 60 segundos. Passou disso, a resposta é 429 `rate_limited` com `Retry-After`. Na pilha local, Accounts e Transfers guardam esses dois limites no Redis, por isso o mesmo chamador gasta um orçamento só em qualquer réplica. Se o Redis cai, os pagamentos voltam para o limite de cada réplica, enquanto a criação de exportação de extrato responde 503 `rate_limit_unavailable` sem fazer nada.

Na pilha local, Accounts e Transfers somam a isso uma cota de escrita por tenant, guardada no Redis e compartilhada por todos os chamadores e todas as réplicas (a demo pública não a liga). A cota é de 3.000 escritas por minuto, a menos que o catálogo de tenants defina outro valor. Acima dela, a resposta é 429 `tenant_quota_exceeded`, com o nome do tenant e a cota dele, e os outros tenants seguem normais. Já quando todas as vagas de escrita estão ocupadas, uma escrita nova espera no máximo um segundo e recebe 503.

Se o Redis cai, a cota falha aberta: as escritas continuam, ainda contidas pelo limite por chamador e pelas vagas de escrita, e uma métrica conta cada escrita decidida sem o Redis. Como a correção do dinheiro nunca dependeu do Redis, uma queda do cache não para os pagamentos. Quem preferir pode configurar o serviço para falhar fechado, com 503.

Na pilha local, dá para pôr também duas réplicas do Accounts atrás de um gateway L7 feito com YARP (`make up-gateway`). Ele escolhe a réplica de cada pedido por duas escolhas aleatórias, sonda `/health/ready` a cada 2 segundos e tira a réplica depois de três falhas de transporte seguidas. Quando uma réplica não consegue responder, as leituras e as escritas com `Idempotency-Key` vão para outra, enquanto uma escrita sem chave recebe 502 e nunca é enviada duas vezes. No desligamento, cada processo avisa que não está pronto, continua atendendo por alguns segundos e só então encerra os streams de eventos abertos com um evento `end`, em vez de cortá-los. A demo pública continua com uma réplica, sem o gateway.

O SLO é de 99,5% de disponibilidade e de 95% das requisições abaixo de 500 ms em 30 dias. Os alertas disparam pela velocidade de queima: 14,4 vezes para o aviso rápido e 6 e 3 vezes para os mais lentos. E, com o Redis fora do ar, as leituras passam a vir do MongoDB.
