# Scaling the Kafka consumers on lag (KEDA)

Use this page to run KEDA on the local k3s cluster, watch two checkout consumers add replicas as their group falls behind and drop back to one once the backlog is gone, and see why the replica ceiling is the topic's partition count. The numbers come from two real runs on one busy machine, so treat them as proof of behavior, not as capacity.

Portuguese original: [../ESCALA-KEDA.md](../ESCALA-KEDA.md)

## What was built

The cluster is the one from the delivery doc ([ENTREGA.md](../ENTREGA.md)): `make k8s-up` starts k3s in a container and applies `deploy/k8s/`. The cluster bootstrap moved out of `scripts/k8s-up.sh` into `scripts/k8s-cluster.sh`, which both targets source, so scaling doesn't bring a second cluster or a second way to start one.

| Piece | Where |
|---|---|
| Kafka (KRaft, one broker, 6 partitions by default), Postgres, and the `antifraud` and `invoices` consumers | `deploy/k8s/scaling/` (its own kustomization, in the `lab` namespace) |
| A `ScaledObject` with the `kafka` trigger for each consumer | `deploy/k8s/scaling/scaledobjects.yaml` |
| Network: Kafka only accepts the consumers and `keda-operator`; Postgres only accepts the consumers | `deploy/k8s/scaling/networkpolicy.yaml` |
| KEDA 2.16.1 install (official manifest checked against a pinned SHA-256), images and secret | `make k8s-keda` (`scripts/k8s-keda.sh`, `scripts/lib/keda.sh`) |
| Live proof: produce a backlog, sample lag and replicas, check the effect | `make k8s-keda-proof` (`scripts/k8s-keda-proof.sh`) |
| Validation without a cluster, also in CI | `make k8s-check` (`scripts/k8s-check.sh`, `scripts/k8s-check.py`) |

The scaling kustomization stays separate from the base on purpose, so `make k8s-up` still works on a cluster without the KEDA CRDs, and you opt into scaling by running `make k8s-keda` afterwards.

## Why these two consumers

`antifraud` subscribes only to `orders.events` and `invoices` only to `payments.events`. Each one joins a group named after the service (`ChoreographyService` uses the service name as the `group.id`), and each topic has 6 partitions (`KAFKA_TOPIC_PARTITIONS`), so up to 6 replicas get real partitions.

Both are safe with more than one replica because every message goes through the Postgres inbox in the same transaction as its effect (`PostgresInbox.ProcessOnceAsync`). A message delivered again after a rebalance doesn't repeat the effect. Anti-fraud writes `fraud_flags` with `ON CONFLICT DO NOTHING`, and invoices are keyed by order id.

`inventory` is left out because it subscribes to two topics, and with the default per-topic assignor any replica above 6 would sit idle. The services that never went to the cluster are left out too.

## The ScaledObject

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

- **The ceiling is the partition count.** In a Kafka group each partition goes to exactly one consumer, so a seventh replica on a 6-partition topic gets nothing and just burns memory. That's why `maxReplicaCount` is 6, why the manifest's `lab/replica-ceiling` annotation says so, and why `allowIdleConsumers: "false"` makes KEDA itself cap the count at the partitions. If `KAFKA_TOPIC_PARTITIONS` changes, the ceiling has to change with it, and `make k8s-check` fails when `maxReplicaCount` goes past the target Deployment's `KAFKA_TOPIC_PARTITIONS`.
- **`lagThreshold: 500`** is the average lag each replica should carry. KEDA asks for `ceil(total lag / 500)` replicas, so 3,000 messages behind already asks for all 6. It's a starting point rather than a calibrated number, like the 1,000-message alert in the Kafka lag doc ([LAG-KAFKA.md](../LAG-KAFKA.md)).
- **`minReplicaCount: 1`**, not zero, because the same pod runs the service's outbox relay. At zero replicas anti-fraud would stop publishing `fraud.suspected` even with no input lag.
- **`cooldownPeriod: 60`** only applies when scaling to zero, which never happens here. The HPA that KEDA creates is what drives 6 back to 1, which is why `advanced.horizontalPodAutoscalerConfig.behavior.scaleDown` sets a 60 s stabilization window and removes at most 2 pods every 15 s. Without it you'd get the HPA default of 300 s.
- **`offsetResetPolicy: earliest`** matches the consumer, which uses `AutoOffsetReset=Earliest`. With `latest`, KEDA would see zero lag for a group that hasn't committed anything yet, while the consumer reads everything from the start.

## Reproduce it

```bash
make k8s-up          # cluster and base services (needs AUTH_SIGNING_KEY in .env)
make k8s-keda        # KEDA, Kafka, Postgres, antifraud, invoices and the ScaledObjects
make k8s-keda-proof  # backlog on orders.events, sampled until it is back to 1 replica
MESSAGES=150000 make k8s-keda-proof
```

The proof builds `MESSAGES` valid `order.created.v1` events (30,000 by default), each with its own `message-id` and a total of 6,000, so anti-fraud writes one `fraud_flags` row per order. It publishes them with `kafka-console-producer` from inside the Kafka pod, samples the group's lag (`kafka-consumer-groups.sh --describe`) and the Deployment's replicas (`spec/ready`) every 5 s, and stops once the lag is zero and the Deployment is back to 1. At the end it checks that `fraud_flags` and the inbox grew by exactly `MESSAGES`, and fails otherwise. The log lands in `.k8s/keda-proof-<date>.log`.

## What was observed live

Both runs happened on 2026-12-14 (UTC), on k3s v1.31.5 in a container, with Docker Desktop sharing 8 GB and 8 cores with about 30 containers from other stacks. The node went `NotReady` for a few seconds during the install and the cluster API stopped answering for a few minutes, so the timings below include that contention.

### Run 1: 30,000 messages

Produced between 01:49:29 and 01:49:31.

| Time (UTC) | Elapsed | Lag | Replicas (spec/ready) |
|---|---|---|---|
| 01:49:41 | 10 s | 27,816 | 1/1 |
| 01:49:49 | 17 s | 24,627 | 5/1 |
| 01:50:03 | 32 s | 17,433 | 6/1 |
| 01:50:40 | 69 s | 472 | 6/1 |
| 01:50:48 | 76 s | 0 | 6/1 |
| 01:51:08 | 97 s | 0 | 6/6 |
| 01:51:26 | 116 s | 0 | 4/4 |
| 01:51:46 | 136 s | 0 | 2/2 |
| 01:51:58 | 148 s | 0 | 1/1 |

KEDA asked for 5 replicas within 17 s and for 6 within 32 s. The new pods, though, took more than a minute to become ready on this machine, and the backlog was gone before that. So in this run the decision to scale worked, but the new replicas never got to help. The Deployment then went from 6 to 4, 2 and 1 in about 40 s and was back to one replica 150 s after the start. The checked effect was `fraud_flags +30000` and `inbox +30000`.

### Run 2: 150,000 messages

Produced between 01:52:15 and 01:52:19. The console producer logged 10 `REQUEST_TIMED_OUT` warnings and retried those sends, and the final check still matched.

| Time (UTC) | Elapsed | Lag | Replicas (spec/ready) |
|---|---|---|---|
| 01:52:20 | 4 s | 148,350 | 1/1 |
| 01:52:26 | 10 s | 138,842 | 5/1 |
| 01:52:41 | 23 s | 130,312 | 5/1 |
| 01:52:53 | 31 s | 129,605 | 6/2 |
| 01:53:37 | 79 s | 104,909 | 6/2 |
| 01:53:45 | 87 s | 98,941 | 6/6 |
| 01:54:27 | 131 s | 6,440 | 6/6 |
| 01:54:34 | 138 s | 0 | 6/6 |
| 01:55:27 | 191 s | 0 | 4/4 |
| 01:55:47 | 210 s | 0 | 2/2 |
| 01:55:59 | 223 s | 0 | 1/1 |

The HPA events tell the same story: size 5 at 01:52:26, 6 at 01:52:42 and 4 at 01:55:27, each with its reason (`above target` going up, `All metrics below target` going down).

Working it out between samples, the group consumed about 950 messages per second between 4 s and 23 s, about 510 per second between 31 s and 79 s while replicas were joining, and about 2,100 per second between 87 s and 131 s with all 6 ready. In other words, with 6 replicas in the group the backlog moved a little more than twice as fast as with one. The middle phase was the slowest; the likely reason is the rebalance that every new replica triggers, which pauses consumption, but that wasn't measured. A pod can start consuming before its readiness probe passes, so "ready" only approximates how many consumers were in the group. The final check was `fraud_flags +150000` and `inbox +150000`, so no effect was lost or repeated across the rebalances on the way up and on the way down.

### A defect the first start found

On the first start the consumers came up before Postgres and `ServiceInitializer` threw an unhandled exception. The pod stayed `Running` without restarting again, with `/health` refusing connections for more than 13 minutes. The cause wasn't investigated. That's why the consumers in the cluster have a `livenessProbe` on `/health` (30 s initial delay), which restarts a process stuck like that; after it was added, both came up on their own.

## What is validated without a cluster

`make k8s-check` runs in CI on every push and needs no cluster:

- it renders `deploy/k8s` and `deploy/k8s/scaling` with `kubectl kustomize`;
- it validates the 22 resources with kubeconform 0.6.7 (binary checked by SHA-256 in CI) in strict mode, against the Kubernetes 1.31.5 schemas and against the KEDA 2.16.1 CRD schemas taken from the same checked manifest that `make k8s-keda` installs;
- it checks rules the schema can't see: `maxReplicaCount` stays at or below the target Deployment's `KAFKA_TOPIC_PARTITIONS`, `minReplicaCount` is at least 1, `consumerGroup` is the service name, `offsetResetPolicy` is `earliest` and `allowIdleConsumers` is false.

## What this does not prove

- It was one node, k3s in a container, on a machine shared with other workloads. None of this is capacity, and throughput per replica changes with the machine.
- Only `antifraud` was scaled live. `invoices` uses the same template and passes `make k8s-check`, and its HPA was up showing `0/500`, but no backlog was ever produced on `payments.events`.
- With several replicas every pod also runs the outbox relay, which reads pending rows without a lock across processes. Two replicas can publish the same outbox row, which the consumer's inbox absorbs, but ordering across replicas isn't guaranteed. No per-key ordering test ran during scaling.
- The metric KEDA uses comes straight from the broker, not from the `lab_kafka_consumer_lag` gauge. Both measure the same thing, but they weren't compared side by side.
- The 500 `lagThreshold` wasn't calibrated against a lag SLO in time.
- Kafka and Postgres in the cluster use `emptyDir`, so their data is gone when the pod restarts. That's enough for the proof, but it isn't persistence.
- The public demo and Compose don't use KEDA; they still run one replica of each consumer.
