# Metas de nível de serviço (SLOs)

As metas dizem quanto de falha o sistema pode ter sem que alguém precise acordar. O alerta não dispara porque uma requisição falhou, e sim porque a falha está consumindo o **orçamento de erro** rápido demais.

## O que é medido

Os dois indicadores vêm da métrica que todo serviço já exporta, `http_server_request_duration_seconds`, por `job` (o nome do serviço).

| Indicador | Definição | Meta | Orçamento |
|---|---|---|---|
| Disponibilidade | requisições sem 5xx, sobre todas | 99,5% em 30 dias | 0,5% |
| Latência | requisições abaixo de 500 ms, sobre todas | 95% em 30 dias | 5% |

Erro 4xx não conta contra a disponibilidade. Quem erra a requisição não derrubou o serviço.

## Como o alerta decide

Cada alerta compara **duas janelas** ao mesmo tempo. A longa mostra que o problema é real, a curta mostra que ele ainda está acontecendo. Sem a curta, um alerta continuaria tocando horas depois de a falha acabar.

| Alerta | Gravidade | Velocidade de queima | Janelas | O orçamento do mês dura |
|---|---|---|---|---|
| `SLOAvailabilityFastBurn` | crítico | 14,4 vezes | 1 h e 5 min | cerca de 2 dias |
| `SLOAvailabilityBurn` | crítico | 6 vezes | 6 h e 30 min | cerca de 5 dias |
| `SLOAvailabilitySlowBurn` | aviso | 3 vezes | 1 dia e 6 h | cerca de 10 dias |
| `SLOLatencyFastBurn` | crítico | 6 vezes | 1 h e 5 min | |
| `SLOLatencyBurn` | aviso | 3 vezes | 6 h e 30 min | |

Os valores seguem o capítulo de alertas sobre SLO do livro *The Site Reliability Workbook*. Crítico vai para a rota `page`, aviso para a rota `ticket`.

### Inibição

Quando a queima rápida de disponibilidade dispara, as duas mais lentas do mesmo serviço ficam suprimidas, porque dizem a mesma coisa com menos urgência. Quando `ServiceSilent` dispara (o serviço parou de reportar), os alertas de taxa de erro e de SLO desse serviço também ficam suprimidos, porque sem métrica eles não significam nada.

<a id="disponibilidade"></a>
## Disponibilidade

Quando `SLOAvailabilityFastBurn` ou `SLOAvailabilityBurn` toca:

1. Veja qual serviço (`job`) e abra o painel do Grafana para a taxa de 5xx dele.
2. Procure o `trace` de uma requisição que falhou no Jaeger. O `correlation_id` liga a requisição ao evento e à mensagem.
3. Se a causa é uma dependência (banco, corretor de mensagens, banco parceiro), o serviço deve devolver 503 e não 500. Confira em `bank.unavailable` e equivalentes.
4. Registre o que aconteceu e quanto do orçamento foi gasto.

<a id="latencia"></a>
## Latência

Quando `SLOLatencyFastBurn` toca:

1. Compare o p95 e o p99 do serviço com a hora anterior.
2. Veja se o atraso está na chamada a outro serviço ou ao banco, pelo trace.
3. Verifique o atraso da projeção (`ProjectionStale`) e o acúmulo no outbox (`OutboxBacklogGrowing`). Eles costumam subir junto.

## O que os testes provam

`make slo-test` roda o `promtool test rules` sobre séries sintéticas, 6 cenários:

- tráfego saudável não dispara nada, em nenhuma das regras de disponibilidade e latência;
- 10% de erro por uma hora dispara a queima rápida, com os rótulos e o texto esperados;
- uma rajada que já acabou **não** dispara, porque a janela curta está limpa;
- um vazamento de 3,7% dispara a queima de 6 horas e **não** dispara a de 1 hora;
- respostas lentas disparam o alerta de latência;
- um serviço sem tráfego não dispara nada (a divisão por zero não vira alerta).

Mutação: tirar a janela curta da regra, ou mudar o limite de 6 para 60 vezes, derruba o teste correspondente. Foi feito sobre uma cópia, fora do repositório.

Em tempo real: com o banco parceiro parado, 40% das chamadas de conciliação do Ledger voltaram 503. Em cerca de 2 minutos o Prometheus disparou os três alertas de disponibilidade, o Alertmanager entregou **só** a queima rápida à rota `page` (as outras duas ficaram suprimidas pela regra de inibição), e `HighServerErrorRate` chegou depois, depois de seus 3 minutos de espera.

## O que não está provado

- **A meta de 99,5% é do laboratório.** Ninguém mediu o que o produto precisa. Os números servem para exercitar o mecanismo.
- **Não há 30 dias de dados.** O Prometheus guarda 2 dias, então a janela de 1 dia da queima lenta é a maior que dá para avaliar de verdade. O orçamento de 30 dias nunca foi calculado.
- **O indicador de latência olha o servidor todo**, sem separar rotas lentas por natureza (relatórios) das rápidas (saldo).
- **O receptor de alertas é um serviço de teste** que só guarda o que recebeu. Não há integração com e-mail, Slack nem um sistema de plantão, então ninguém é acordado de verdade.
- **O Alertmanager guarda o estado no disco do contêiner.** Reiniciar o contêiner perde os silêncios criados à mão.
