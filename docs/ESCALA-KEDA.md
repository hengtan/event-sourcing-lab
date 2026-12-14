# Escala dos consumidores Kafka pelo atraso (KEDA)

Com esta página você sobe o KEDA no k3s local, vê dois consumidores do checkout ganharem réplicas quando o atraso do grupo cresce e voltarem a uma réplica quando a fila esvazia, e entende por que o teto de réplicas é o número de partições do tópico. Os números vieram de duas execuções reais numa máquina só e ocupada, então leia como prova de comportamento, não como capacidade.

Versão em inglês: [en/KEDA-SCALING.md](en/KEDA-SCALING.md).

## O que foi construído

O cluster é o mesmo do [ENTREGA.md](ENTREGA.md): o `make k8s-up` sobe o k3s em contêiner e aplica `deploy/k8s/`. O bootstrap do cluster saiu do `scripts/k8s-up.sh` para o `scripts/k8s-cluster.sh`, que os dois alvos usam, e por isso a escala não cria um segundo cluster nem um segundo jeito de subir.

| Peça | Onde |
|---|---|
| Kafka (KRaft, um broker, 6 partições por padrão), Postgres e os consumidores `antifraud` e `invoices` | `deploy/k8s/scaling/` (uma kustomization à parte, no namespace `lab`) |
| `ScaledObject` com o gatilho `kafka` para cada consumidor | `deploy/k8s/scaling/scaledobjects.yaml` |
| Rede: o Kafka só aceita os consumidores e o `keda-operator`; o Postgres só aceita os consumidores | `deploy/k8s/scaling/networkpolicy.yaml` |
| Instalação do KEDA 2.16.1 (manifesto oficial conferido por SHA-256), imagens e segredo | `make k8s-keda` (`scripts/k8s-keda.sh`, `scripts/lib/keda.sh`) |
| Prova ao vivo: produz um backlog, amostra atraso e réplicas, confere o efeito | `make k8s-keda-proof` (`scripts/k8s-keda-proof.sh`) |
| Validação sem cluster, também no CI | `make k8s-check` (`scripts/k8s-check.sh`, `scripts/k8s-check.py`) |

A kustomization da escala fica separada da base de propósito: o `make k8s-up` continua funcionando num cluster sem os CRDs do KEDA, e quem quer a escala roda `make k8s-keda` depois.

## Por que estes dois consumidores

O `antifraud` assina só `orders.events` e o `invoices` assina só `payments.events`. Cada um entra num grupo com o próprio nome (`ChoreographyService` usa o nome do serviço como `group.id`), e cada tópico tem 6 partições (`KAFKA_TOPIC_PARTITIONS`). Assim, até 6 réplicas recebem partições de verdade.

Os dois são seguros com mais de uma réplica porque cada mensagem passa pela caixa de entrada no Postgres na mesma transação do efeito (`PostgresInbox.ProcessOnceAsync`), então uma mensagem entregue de novo depois de um rebalance não repete o efeito. O antifraude grava `fraud_flags` com `ON CONFLICT DO NOTHING`, e a nota fiscal usa o id do pedido como chave.

Ficaram de fora o `inventory`, que assina dois tópicos e com o assignor padrão por tópico deixaria réplicas ociosas acima de 6, e os serviços que não foram para o cluster.

## O ScaledObject

```yaml
minReplicaCount: 1
maxReplicaCount: 6
pollingInterval: 5
cooldownPeriod: 60
triggers:
  - type: kafka
    metadata:
      consumerGroup: antifraud
      topic: orders.events
      lagThreshold: "500"
      offsetResetPolicy: earliest
      allowIdleConsumers: "false"
```

- **O teto é o número de partições.** Num grupo Kafka, cada partição vai para um consumidor só, então a sétima réplica de um tópico com 6 partições não recebe nada e só gasta memória. Por isso `maxReplicaCount` é 6, a anotação `lab/replica-ceiling` do manifesto diz o mesmo, e `allowIdleConsumers: "false"` faz o próprio KEDA limitar a conta ao número de partições. Se `KAFKA_TOPIC_PARTITIONS` mudar, o teto precisa mudar junto, e o `make k8s-check` falha quando `maxReplicaCount` passa do valor de `KAFKA_TOPIC_PARTITIONS` do Deployment alvo.
- **`lagThreshold: 500`** é o atraso médio que cada réplica deve carregar. O KEDA pede `ceil(atraso total / 500)` réplicas, então 3.000 mensagens atrasadas já pedem as 6. O valor é um ponto de partida, não um número calibrado, como o alerta de 1.000 do [LAG-KAFKA.md](LAG-KAFKA.md).
- **`minReplicaCount: 1`** e não zero, porque o mesmo pod roda o relay do outbox do serviço. Com zero réplicas, o antifraude deixaria de publicar `fraud.suspected` mesmo sem atraso de entrada.
- **`cooldownPeriod: 60`** só vale para descer até zero, o que aqui nunca acontece. Quem controla a descida de 6 para 1 é o HPA que o KEDA cria, e por isso `advanced.horizontalPodAutoscalerConfig.behavior.scaleDown` traz uma janela de estabilização de 60 s e no máximo 2 pods removidos a cada 15 s. Sem isso, o padrão do HPA seria esperar 300 s.
- **`offsetResetPolicy: earliest`** acompanha o consumidor, que usa `AutoOffsetReset=Earliest`. Com `latest`, o KEDA veria atraso zero num grupo que ainda não confirmou nada, enquanto o consumidor leria tudo desde o começo.

## Como reproduzir

```bash
make k8s-up          # cluster e serviços base (precisa de AUTH_SIGNING_KEY no .env)
make k8s-keda        # KEDA, Kafka, Postgres, antifraud, invoices e os ScaledObjects
make k8s-keda-proof  # backlog em orders.events e amostragem até voltar a 1 réplica
MESSAGES=150000 make k8s-keda-proof
```

A prova gera `MESSAGES` eventos `order.created.v1` válidos (30.000 por padrão), cada um com `message-id` próprio e total de 6.000, o que faz o antifraude gravar uma linha em `fraud_flags` por pedido. Ela publica tudo pelo `kafka-console-producer` de dentro do pod do Kafka, amostra a cada 5 s o atraso do grupo (`kafka-consumer-groups.sh --describe`) e as réplicas do Deployment (`spec/ready`) e para quando o atraso é zero e o Deployment voltou a 1. No fim, ela confere que `fraud_flags` e a caixa de entrada cresceram exatamente `MESSAGES`, e falha se não. O registro fica em `.k8s/keda-proof-<data>.log`.

## O que foi observado ao vivo

As duas execuções foram em 14/12/2026 (UTC), no k3s v1.31.5 em contêiner, com o Docker Desktop dividindo 8 GB e 8 núcleos com cerca de 30 outros contêineres de outras pilhas. O nó chegou a ficar `NotReady` por alguns segundos durante a instalação, e a API do cluster deixou de responder por alguns minutos, então os tempos abaixo incluem essa disputa.

### Execução 1: 30.000 mensagens

Produzidas entre 01:49:29 e 01:49:31.

| Hora (UTC) | Decorrido | Atraso | Réplicas (spec/ready) |
|---|---|---|---|
| 01:49:41 | 10 s | 27.816 | 1/1 |
| 01:49:49 | 17 s | 24.627 | 5/1 |
| 01:50:03 | 32 s | 17.433 | 6/1 |
| 01:50:40 | 69 s | 472 | 6/1 |
| 01:50:48 | 76 s | 0 | 6/1 |
| 01:51:08 | 97 s | 0 | 6/6 |
| 01:51:26 | 116 s | 0 | 4/4 |
| 01:51:46 | 136 s | 0 | 2/2 |
| 01:51:58 | 148 s | 0 | 1/1 |

O KEDA pediu 5 réplicas em menos de 17 s e 6 em menos de 32 s. Só que os pods novos levaram mais de um minuto para ficar prontos nessa máquina, e a fila esvaziou antes disso. Nesta execução, portanto, a decisão de escalar funcionou, mas as réplicas novas não chegaram a ajudar. Depois, o Deployment desceu de 6 para 4, 2 e 1 em cerca de 40 s, e voltou a 1 réplica 150 s depois do início. O efeito conferido foi `fraud_flags +30000` e `inbox +30000`.

### Execução 2: 150.000 mensagens

Produzidas entre 01:52:15 e 01:52:19. O produtor de console teve 10 avisos de `REQUEST_TIMED_OUT` e repetiu os envios, e mesmo assim a conferência final bateu.

| Hora (UTC) | Decorrido | Atraso | Réplicas (spec/ready) |
|---|---|---|---|
| 01:52:20 | 4 s | 148.350 | 1/1 |
| 01:52:26 | 10 s | 138.842 | 5/1 |
| 01:52:41 | 23 s | 130.312 | 5/1 |
| 01:52:53 | 31 s | 129.605 | 6/2 |
| 01:53:37 | 79 s | 104.909 | 6/2 |
| 01:53:45 | 87 s | 98.941 | 6/6 |
| 01:54:27 | 131 s | 6.440 | 6/6 |
| 01:54:34 | 138 s | 0 | 6/6 |
| 01:55:27 | 191 s | 0 | 4/4 |
| 01:55:47 | 210 s | 0 | 2/2 |
| 01:55:59 | 223 s | 0 | 1/1 |

Os eventos do HPA confirmam a mesma linha do tempo: tamanho 5 às 01:52:26, 6 às 01:52:42 e 4 às 01:55:27, cada um com o motivo (`above target` na subida, `All metrics below target` na descida).

Fazendo a conta entre as amostras, o grupo consumiu cerca de 950 mensagens por segundo entre 4 s e 23 s, cerca de 510 por segundo entre 31 s e 79 s, enquanto as réplicas entravam no grupo, e cerca de 2.100 por segundo entre 87 s e 131 s, com as 6 prontas. Ou seja, com as 6 réplicas no grupo a fila andou pouco mais de duas vezes mais rápido que com uma. A fase do meio foi a mais lenta; a explicação provável são os rebalances a cada réplica nova, que pausam o consumo, mas isso não foi medido. Um pod pode começar a consumir antes de a sondagem de prontidão passar, então "ready" é só uma aproximação de quantos consumidores estavam no grupo. A conferência final foi `fraud_flags +150000` e `inbox +150000`, ou seja, nenhum efeito perdido nem repetido durante os rebalances de subida e de descida.

### Um defeito que a subida achou

Na primeira subida, os consumidores iniciaram antes do Postgres e o `ServiceInitializer` lançou uma exceção não tratada. O pod continuou `Running`, sem reiniciar de novo, com o `/health` recusando conexão por mais de 13 minutos. A causa não foi investigada. Por isso os consumidores do cluster têm `livenessProbe` em `/health` (30 s de espera inicial), que reinicia um processo nesse estado; depois disso, os dois subiram sozinhos.

## O que é validado sem cluster

O `make k8s-check` roda no CI a cada push e não precisa de cluster:

- renderiza `deploy/k8s` e `deploy/k8s/scaling` com `kubectl kustomize`;
- valida os 22 recursos com o kubeconform 0.6.7 (binário conferido por SHA-256 no CI) em modo estrito contra os esquemas do Kubernetes 1.31.5, e contra os esquemas dos CRDs do KEDA 2.16.1 tirados do mesmo manifesto conferido que o `make k8s-keda` instala;
- confere regras que o esquema não vê: `maxReplicaCount` não passa de `KAFKA_TOPIC_PARTITIONS` do Deployment alvo, `minReplicaCount` é pelo menos 1, o `consumerGroup` é o nome do serviço, `offsetResetPolicy` é `earliest` e `allowIdleConsumers` é falso.

## O que isto não prova

- Foi um nó só, num k3s em contêiner, numa máquina dividida com outras cargas. Nada aqui é capacidade, e a vazão por réplica muda com a máquina.
- Só o `antifraud` foi escalado ao vivo. O `invoices` usa o mesmo molde e passou pelo `make k8s-check`, e o HPA dele ficou de pé com `0/500`, mas nenhum backlog foi produzido em `payments.events`.
- Com várias réplicas, cada pod também roda o relay do outbox, que lê as linhas pendentes sem trava entre processos. Duas réplicas podem publicar a mesma linha do outbox, o que a caixa de entrada de quem consome absorve, mas a ordem entre réplicas não é garantida. Não houve teste de ordem por chave durante a escala.
- A métrica que o KEDA usa vem direto do broker, não do gauge `lab_kafka_consumer_lag`; os dois medem a mesma coisa, mas não foram comparados lado a lado.
- O `lagThreshold` de 500 não foi calibrado contra um SLO de atraso em tempo.
- O Kafka e o Postgres do cluster usam `emptyDir`, ou seja, os dados somem quando o pod reinicia. Isso basta para a prova, mas não é persistência.
- A demo pública e o Compose não usam KEDA; lá continua uma réplica de cada consumidor.
