import json
import os
import sys

import yaml


def crd_schemas(keda_manifest, out_dir):
    written = []
    with open(keda_manifest) as f:
        for doc in yaml.safe_load_all(f):
            if not doc or doc.get("kind") != "CustomResourceDefinition":
                continue
            kind = doc["spec"]["names"]["kind"].lower()
            for version in doc["spec"]["versions"]:
                path = os.path.join(out_dir, f"{kind}_{version['name']}.json")
                with open(path, "w") as out:
                    json.dump(version["schema"]["openAPIV3Schema"], out)
                written.append(os.path.basename(path))
    return written


def env_of(container, name):
    for item in container.get("env", []):
        if item.get("name") == name:
            return item.get("value")
    return None


def scaling_invariants(rendered):
    with open(rendered) as f:
        docs = [d for d in yaml.safe_load_all(f) if d]
    deployments = {d["metadata"]["name"]: d for d in docs if d["kind"] == "Deployment"}
    scaled = [d for d in docs if d["kind"] == "ScaledObject"]
    errors = []
    if not scaled:
        errors.append("no ScaledObject in deploy/k8s/scaling")
    for so in scaled:
        name = so["metadata"]["name"]
        spec = so["spec"]
        target = deployments.get(spec["scaleTargetRef"]["name"])
        if target is None:
            errors.append(f"{name}: scaleTargetRef {spec['scaleTargetRef']['name']} is not a Deployment in the kustomization")
            continue
        container = target["spec"]["template"]["spec"]["containers"][0]
        partitions = env_of(container, "KAFKA_TOPIC_PARTITIONS")
        if partitions is None:
            errors.append(f"{name}: target does not pin KAFKA_TOPIC_PARTITIONS, so the replica ceiling cannot be checked")
            continue
        if spec.get("minReplicaCount", 0) < 1:
            errors.append(f"{name}: minReplicaCount must be at least 1, the outbox relay of the service lives in the same pod")
        if spec["maxReplicaCount"] > int(partitions):
            errors.append(f"{name}: maxReplicaCount {spec['maxReplicaCount']} is above the {partitions} partitions of the topic")
        for trigger in spec["triggers"]:
            meta = trigger["metadata"]
            if trigger["type"] != "kafka":
                errors.append(f"{name}: trigger {trigger['type']} is not kafka")
                continue
            if meta.get("consumerGroup") != target["metadata"]["name"]:
                errors.append(f"{name}: consumerGroup {meta.get('consumerGroup')} is not the service name, which is the group the service joins")
            if meta.get("offsetResetPolicy") != "earliest":
                errors.append(f"{name}: offsetResetPolicy must be earliest, like the consumer (AutoOffsetReset=Earliest)")
            if meta.get("allowIdleConsumers", "false") != "false":
                errors.append(f"{name}: allowIdleConsumers would let replicas pass the partition count")
        print(f"{name}: {spec['minReplicaCount']} to {spec['maxReplicaCount']} replicas, {partitions} partitions, lagThreshold {spec['triggers'][0]['metadata']['lagThreshold']}")
    return errors


if __name__ == "__main__":
    command = sys.argv[1]
    if command == "schemas":
        print(" ".join(crd_schemas(sys.argv[2], sys.argv[3])))
    elif command == "invariants":
        problems = scaling_invariants(sys.argv[2])
        for problem in problems:
            print(problem, file=sys.stderr)
        sys.exit(1 if problems else 0)
