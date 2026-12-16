# Alertas que chegam a alguém e logs num só lugar

Com esta página você faz duas coisas que antes dependiam de olhar a tela certa na hora certa: recebe o alerta num endpoint de webhook, já roteado, agrupado e sem o ruído que outro alerta explica, e acha o log de uma requisição pelo correlation id sem abrir container por container. Tudo roda no perfil `observability` do Compose, sem serviço externo, e os dois caminhos têm teste de integração contra os containers de verdade.

Versão em inglês: [en/ALERTING-AND-LOGS.md](en/ALERTING-AND-LOGS.md)

## O que sobe

```bash
make up-tracing
```

| Peça | Papel | Onde |
|---|---|---|
| Alertmanager 0.28 | Recebe os alertas do Prometheus, roteia, agrupa e inibe | http://localhost:9094, `infra/observability/alertmanager.yml` |
| `Lab.AlertSink.Api` | Receptor de webhook de teste, guarda cada alerta e a entrega em que chegou | http://localhost:5093/alerts |
| Loki 3.5 | Guarda e indexa os logs, com retenção de 72 horas | http://localhost:3110, `infra/observability/loki.yml` |
| Grafana Alloy 1.9 | Lê a saída de cada container do projeto Compose pelo socket do Docker e envia ao Loki | `infra/observability/alloy.alloy` |
| Grafana | Datasource `Loki` já provisionado, com link do `TraceId` para o Jaeger | http://localhost:3100, aba Explore |

Medido nesta máquina com a pilha parada em repouso, o Loki ocupou cerca de 120 MB de memória, o Alloy 45 MB, o Alertmanager 21 MB e o receptor 37 MB.

## Alertas: do Prometheus até o webhook

O Prometheus avalia as regras de `alerts.yml` e `slo.yml` e entrega o que dispara ao Alertmanager. A partir daí, o caminho é este:

| Etapa | Regra | Por quê |
|---|---|---|
| Rota | `severity="critical"` vai para `sink-page`; todo o resto, inclusive alerta sem severidade, cai em `sink-ticket` | Só o que exige alguém agora deve acordar alguém, e um alerta mal rotulado ainda chega a algum lugar |
| Agrupamento | `group_by: [alertname, job]`, `group_wait` de 5 s, `group_interval` de 30 s e `repeat_interval` de 4 h | Dez instâncias com o mesmo problema viram uma notificação, e não dez |
| Inibição | `SLOAvailabilityFastBurn` cala as queimas mais lentas do mesmo `job`, e `ServiceSilent` cala `HighServerErrorRate` e os alertas de SLO do mesmo `job` | Um serviço que parou de mandar métrica explica a taxa de erro esquisita, então avisar as duas coisas só gera ruído |
| Resolução | `send_resolved: true` nos dois receptores | Quem recebeu o alerta também fica sabendo que ele acabou |

O receptor responde `GET /alerts` com uma linha por alerta, e cada linha traz a rota (`page` ou `ticket`), o receptor que o Alertmanager usou, o `groupKey` e o número da entrega. Assim, dois alertas que vieram na mesma chamada de webhook mostram o mesmo número, e é isso que permite provar o agrupamento.

### Alerta que fica aceso enquanto o dinheiro está parado

O `SagaNeedsAttention` contava as sagas que pararam nos últimos 5 minutos (`increase(lab_saga_outcomes_total{status="needs_attention"}[5m])`). Uma saga parada continuava parada, mas o contador não subia de novo, e o alerta se resolvia sozinho, avisando o Alertmanager de que estava tudo bem. Agora ele lê o medidor `lab_saga_parked`, que o Transfers recalcula a cada varredura da fila de atenção, e fica aceso enquanto houver uma saga parada, até alguém a liberar e ela terminar. Duas réplicas que veem a mesma fila dão um alerta só, porque a regra toma o máximo por `job` e `saga`.

O `MoneyInTransitTooLong` olha `lab_saga_unsettled_oldest_age_seconds`, a idade da transferência mais velha cujo débito não chegou ao destino nem voltou, e dispara quando ela passa de 5 minutos por 1 minuto seguido. A idade conta desde o início da saga, não desde o débito, então inclui a espera na fila de admissão antes dele: o número pode sobrar, mas nunca fica abaixo do tempo que o dinheiro passou fora. Uma saga que acerta tudo em segundos não acende nada. Os dois alertas são críticos, vão para `sink-page` e apontam para `/ops/transfers/attention` e `/ops/transfers/in-transit` ([SAGA-VS-TEMPORAL.md](SAGA-VS-TEMPORAL.md)).

### Como disparar um alerta sintético à mão

O Alertmanager aceita alertas direto pela API, o que serve para testar a rota sem esperar uma falha de verdade:

```bash
curl -s -H 'Content-Type: application/json' localhost:9094/api/v2/alerts -d '[{
  "labels": {"alertname": "LabSyntheticCritical", "job": "manual", "severity": "critical"},
  "annotations": {"summary": "teste manual"}
}]'
sleep 6
curl -s localhost:5093/alerts
```

## Logs: do container até a busca pelo correlation id

Antes, cada serviço escrevia no console no formato padrão do .NET, sem o escopo de log, ou seja, o correlation id ficava fora da linha. Agora duas coisas mudaram no `Lab.Web`, que todos os serviços HTTP usam.

A primeira é que, dentro de um container (a imagem oficial define `DOTNET_RUNNING_IN_CONTAINER=true`), o console passa a escrever um objeto JSON por linha, com os escopos e o horário em UTC. Um `Logging:Console:FormatterName` configurado explicitamente continua valendo, e um `dotnet run` na sua máquina mantém o formato legível. A segunda é que toda requisição, menos as sondas de `/health`, deixa uma linha da categoria `Lab.Web.Requests` com método, template da rota, status, tempo em milissegundos e o correlation id, tanto na mensagem quanto no escopo.

A linha usa o template (`/accounts/{id:guid}`) e não o caminho real, por isso o id da conta não entra na mensagem. Uma requisição sem rota aparece como `unmatched`, e uma exceção não tratada aparece como 500.

```json
{"Timestamp":"2026-12-15T15:11:43.357Z","EventId":2001,"LogLevel":"Information","Category":"Lab.Web.Requests",
 "Message":"HTTP GET unmatched answered 404 in 3 ms (correlation manual-2)",
 "State":{"Method":"GET","Route":"unmatched","StatusCode":404,"ElapsedMs":3,"CorrelationId":"manual-2"},
 "Scopes":[{"TraceId":"1c9fda34...","SpanId":"551ee7d4..."},{"RequestPath":"/nothing"},{"CorrelationId":"manual-2"}]}
```

O Alloy descobre só os containers cujo rótulo `com.docker.compose.project` é o do lab (`LAB_COMPOSE_PROJECT`, padrão `event-sourcing-lab`), então outros projetos na mesma máquina não vão parar no Loki. Cada fluxo ganha três rótulos, `project`, `service` e `container`, e o nível do log vira o rótulo `level`. O correlation id fica de fora dos rótulos de propósito, porque um rótulo por requisição explode o índice do Loki; ele é encontrado por filtro de texto ou pelo parser JSON, que o Loki aplica na hora da consulta.

### Como buscar

No Grafana, abra Explore, escolha `Loki` e use uma das consultas:

```logql
{service=~".+"} |= "manual-2"
{service="identity"} | json | State_CorrelationId="manual-2"
{service=~".+", level="Error"}
```

A primeira acha o id em qualquer linha de qualquer serviço, inclusive em logs que não são da requisição, como os do consumidor Kafka, que abre o mesmo escopo. A segunda é exata, porque compara o campo. Ao abrir uma linha, o campo derivado `TraceId` vira um link para o trace no Jaeger.

## Retenção e custo

O lab guarda pouco de propósito, e vale entender o que isso significa antes de copiar a configuração.

- O Loki guarda 72 horas num volume local (`loki-data`). O compactor apaga o que passou disso, e uma consulta não olha mais para trás que 72 horas. Logs com mais de 24 horas de atraso são recusados na entrada.
- A ingestão tem teto de 4 MB/s com rajada de 8 MB, por tenant. Um serviço que entra em laço de erro bate nesse teto, e o Alloy passa a repetir o envio, o que pode atrasar os logs dos outros serviços.
- O custo de um sistema de logs cresce com o volume escrito, e não com o número de serviços. Medida nos logs do Identity, a linha por requisição ficou entre 1,0 e 1,25 KB em JSON, ou seja, 100 requisições por segundo produzem cerca de 10 GB por dia antes da compressão. Num serviço gerenciado que cobra por GB ingerido, esse é o número que define a conta. As sondas de `/health` ficam de fora pelo mesmo motivo.
- Os rótulos são poucos e de baixa cardinalidade (projeto, serviço, container e nível). Cada combinação nova de rótulos vira um fluxo separado no índice, por isso id de conta, de pedido ou de correlação nunca deve virar rótulo.
- O Alertmanager guarda silêncios e o registro de notificações no disco do container, e reiniciar o container perde esse estado.

## O que os testes provam

Os testes ficam em `tests/Integration/Lab.Observability.IntegrationTests` e nos testes unitários do `Lab.Web`.

- Oito testes unitários, com 12 casos (`RequestLogTests`), sobem um serviço de verdade em Kestrel e conferem que cada requisição gera uma linha com o correlation id na mensagem, nos campos e no escopo; que a linha traz o template e não o id do caminho na mensagem; que, sem header, o id é o mesmo que o serviço devolveu; que uma exceção vira 500; que `/health` não gera linha; e que só um container sem formatador explícito passa a escrever JSON com escopos.
- Um teste do receptor, em processo, confere que alertas da mesma chamada de webhook dividem o número da entrega e que a chamada seguinte recebe o próximo.
- Quatro testes contra o Alertmanager em container disparam alertas sintéticos pela API v2 e leem o receptor: o crítico chega à rota `page` com as duas instâncias numa só entrega; o aviso e o alerta sem severidade chegam a `ticket` em entregas separadas; o `ServiceSilent` inibe o `HighServerErrorRate` do mesmo `job`, mas não o de outro `job`; e um alerta encerrado volta como `resolved`. Cada teste usa um `job` próprio, por isso rodar de novo não confunde os resultados.
- Dois testes contra Loki e Alloy em container mandam uma requisição ao Identity com um correlation id novo e a acham no Loki, uma vez pelo texto e outra pelo campo JSON, com o rótulo `service`, o nível `Information`, a categoria `Lab.Web.Requests` e um `TraceId` de 32 caracteres no escopo.
- Quatro testes de regra em `infra/observability/tests/alerts_test.yml`, rodados pelo `make slo-test`, provam que o `SagaNeedsAttention` continua aceso aos 3 e aos 45 minutos com a saga parada, mesmo com o contador antigo parado, que ele se apaga quando a saga sai da fila, que duas réplicas dão um alerta só e que o `MoneyInTransitTooLong` ainda não dispara aos 6 minutos, dispara aos 8 e aos 40 e se resolve quando o dinheiro chega. Voltar a regra antiga, com `increase(...[5m])`, derruba esses testes.
- O `make slo-test`, que roda no CI, agora também confere com `amtool` que crítico vai para `sink-page`, aviso e alerta sem severidade vão para `sink-ticket`, valida a configuração do Loki e analisa a do Alloy.

Os testes de container se pulam quando as portas 9094 e 5093, ou 3110 e 5088, não respondem. Para rodá-los, suba `make up-tracing` e o Identity (`make up-services`), ou aponte `OBSERVABILITY_PROBE_URL` para outro serviço HTTP do lab.

Testei também as mutações. Tirar a regra de inibição do `ServiceSilent` e mandar o crítico para `sink-ticket` derrubou os dois testes correspondentes, agrupar também por `instance` derrubou o teste de agrupamento, e parar o Alloy derrubou os dois testes de log.

Três cuidados apareceram nos testes e valem para quem dispara alertas à mão. Um alerta sintético com `startsAt` mais antigo que o `group_wait` é entregue na hora, sem esperar os outros do grupo, e numa das execuções isso separou as duas instâncias em entregas diferentes; por isso os testes mandam `startsAt` no instante atual. O inibidor fica sabendo do alerta de origem de forma assíncrona, então a origem precisa chegar ao receptor antes de o alvo disparar, que é a mesma ordem de uma queda real. Por fim, o Alertmanager só manda o `resolved` de um alerta que ele já registrou como notificado, e esse registro acontece logo depois da chamada do webhook, por isso o teste espera um instante antes de encerrar o alerta.

## O que ainda não foi provado

- Ninguém é acordado de verdade. O receptor é um serviço de teste que guarda o que recebeu em memória; não há e-mail, chat nem sistema de plantão, e a reentrega quando o webhook falha não foi exercitada.
- O caminho completo a partir de uma regra do Prometheus foi provado antes, na falha provocada da [página de SLO](SLO.md). Os testes novos entram direto no Alertmanager, então provam rota, agrupamento, inibição e resolução, mas não a avaliação das regras.
- Os dois alertas da saga parada foram provados com o `promtool` sobre séries sintéticas, e o teste de integração do Transfers confere o que a varredura entrega ao medidor (uma saga parada, uma com dinheiro em trânsito, idade acima de zero, e tudo zero depois da retomada), mas ninguém viu os dois dispararem num Prometheus em execução recebendo o medidor de um Transfers de verdade.
- O teste de log usa o Identity. Os outros serviços passam pelo mesmo `Lab.Web` e pelo mesmo Alloy, mas não foram consultados no Loki um a um, e os workers que não usam `Lab.Web` não ganharam a linha por requisição.
- O escopo do ASP.NET Core inclui `RequestPath` com o caminho real, ou seja, o id da conta não está na mensagem, mas está na linha JSON. Nada mascara isso hoje.
- A retenção de 72 horas e o teto de ingestão não foram exercitados com volume; os números de custo acima são conta, não medição de carga.
- O Loki roda num processo só, com disco local. Não há réplica, armazenamento de objetos nem backup, e perder o volume perde os logs.
- O Alloy precisa do socket do Docker, o que dá a ele acesso amplo ao host. Isso serve para um lab local, mas não foi pensado para produção nem para o VPS da demo, que continua sem Loki e sem Alertmanager.
