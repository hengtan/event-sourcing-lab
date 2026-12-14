#!/usr/bin/env bash
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"
export KUBECONFIG="$PWD/.k8s/kubeconfig"
MESSAGES="${MESSAGES:-30000}"
TIMEOUT="${TIMEOUT:-900}"
group=antifraud
topic=orders.events
log=".k8s/keda-proof-$(date -u +%Y%m%dT%H%M%SZ).log"

k() { kubectl -n lab "$@"; }
kafka() { k exec -i deploy/kafka -- env KAFKA_HEAP_OPTS="-Xmx96m" "$@"; }
sql() { k exec deploy/postgres -- psql -U lab -d "$group" -tAc "$1" | tr -d '[:space:]'; }
lag() {
  kafka /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server localhost:9092 --describe --group "$group" 2>/dev/null |
    awk -v t="$topic" '$2 == t && $6 ~ /^[0-9]+$/ { s += $6 } END { print s + 0 }'
}
replicas() { k get deploy "$group" -o jsonpath='{.spec.replicas}/{.status.readyReplicas}'; }
say() { echo "$*" | tee -a "$log"; }

partitions=$(kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:9092 --describe --topic "$topic" | grep -c "Partition: ")
flags_before=$(sql "SELECT count(*) FROM fraud_flags")
inbox_before=$(sql "SELECT count(*) FROM inbox WHERE consumer = '$group'")
say "topic $topic has $partitions partitions; scaledobject: $(k get scaledobject "$group" -o jsonpath='min {.spec.minReplicaCount} max {.spec.maxReplicaCount} lagThreshold {.spec.triggers[0].metadata.lagThreshold}')"
say "before: replicas $(replicas) lag $(lag) fraud_flags $flags_before inbox $inbox_before"

python3 - "$MESSAGES" <<'EOF' > .k8s/keda-proof-messages.txt
import json, sys, uuid
for _ in range(int(sys.argv[1])):
    order = str(uuid.uuid4())
    payload = {"orderId": order, "customerId": str(uuid.uuid4()), "customerEmail": "load@example.test",
               "lines": [{"sku": "SKU-LOAD", "quantity": 1, "unitPrice": 6000}], "total": 6000}
    print(f"message-id:{uuid.uuid4()},type:order.created.v1\t{order}\t{json.dumps(payload, separators=(',', ':'))}")
EOF

started=$(date +%s)
say "$(date -u +%H:%M:%SZ) producing $MESSAGES order.created.v1 messages"
kafka /opt/kafka/bin/kafka-console-producer.sh --bootstrap-server localhost:9092 --topic "$topic" \
  --property parse.headers=true --property parse.key=true --property key.separator=$'\t' \
  --producer-property linger.ms=20 --producer-property batch.size=262144 < .k8s/keda-proof-messages.txt
say "$(date -u +%H:%M:%SZ) produced in $(( $(date +%s) - started ))s"

peak=0
seen_max=0
printf '%-10s %8s %8s %10s\n' time elapsed lag spec/ready | tee -a "$log"
while :; do
  now=$(date +%s)
  current_lag=$(lag)
  current=$(replicas)
  spec=${current%%/*}
  [ "$spec" -gt "$peak" ] && peak=$spec
  [ "$spec" -ge "$partitions" ] && seen_max=1
  printf '%-10s %7ss %8s %10s\n' "$(date -u +%H:%M:%SZ)" "$(( now - started ))" "$current_lag" "$current" | tee -a "$log"
  if [ "$current_lag" -eq 0 ] && [ "$spec" -le 1 ] && [ "$peak" -gt 1 ]; then
    break
  fi
  if [ $(( now - started )) -gt "$TIMEOUT" ]; then
    say "FAIL timed out after ${TIMEOUT}s"
    exit 1
  fi
  sleep 5
done

flags_after=$(sql "SELECT count(*) FROM fraud_flags")
inbox_after=$(sql "SELECT count(*) FROM inbox WHERE consumer = '$group'")
say "after: peak replicas $peak (reached the partition count: $([ "$seen_max" -eq 1 ] && echo yes || echo no)), back to $(replicas) in $(( $(date +%s) - started ))s"
say "fraud_flags +$(( flags_after - flags_before )) inbox +$(( inbox_after - inbox_before )) for $MESSAGES messages"
if [ $(( flags_after - flags_before )) -ne "$MESSAGES" ] || [ $(( inbox_after - inbox_before )) -ne "$MESSAGES" ]; then
  say "FAIL every message must have exactly one effect"
  exit 1
fi
say "log saved to $log"
