.PHONY: bootstrap doctor lab lab-stop deploy-test vps-policy api-breaking api-breaking-test test-timing ledger-model up-gateway down-gateway replay-test replay-approve replay-record seed-check docs-public docs-public-check docs-public-ack screenshots screenshots-check docs-study docs-visual docs-visual-check up-bff logs-bff web-e2e-refresh load k8s-up k8s-down k8s-keda k8s-keda-proof k8s-check slo-test hooks secret-scan up-agents up-servicebus web web-test web-e2e key jwt-key openapi audit client smoke demo up-tracing up-infra up up-services up-all up-checkout down-checkout up-transfers up-ledger reconcile-internal ledger-verify ledger-repair-balances ledger-correct-journal ledger-accept-journal up-replica test down logs ps connector clean test-cdc
C=docker compose -f infra/docker-compose.yml --env-file .env
UP_BUILD?=--build

up:
	$(C) --profile core up -d
bootstrap:
	python3 scripts/onboarding.py bootstrap
doctor:
	python3 scripts/onboarding.py doctor
lab:
	bash scripts/lab.sh
lab-stop:
	@if [ -s .lab/web.pid ]; then pid="$$(cat .lab/web.pid)"; \
	  if ps -p "$$pid" -o command= 2>/dev/null | grep -Eq '/vite( |$$)'; then kill "$$pid"; echo "console stopped"; \
	  else echo "pid $$pid in .lab/web.pid is not the console any more, so nothing was stopped"; fi; rm -f .lab/web.pid; fi
audit:
	python3 scripts/audit-contracts.py
client:
	cd clients/typescript && npm ci && npm run generate && npm run check
load:
	node scripts/load/load.mjs
smoke:
	set -a; . ./.env; set +a; cd clients/typescript && npm run smoke
up-bff:
	$(C) --profile core --profile services up -d $(UP_BUILD) bff
	timeout 120 bash -c 'until curl -fs http://localhost:5094/health >/dev/null; do sleep 2; done'
logs-bff:
	$(C) --profile core --profile services logs -f --tail=100 bff
up-gateway:
	ACCOUNTS_REDIS_CONNECTION=redis:6379 ACCOUNTS_DRAIN_SECONDS=5 $(C) --profile core --profile services --profile gateway up -d $(UP_BUILD) eventstore mongo redis minio accounts-api accounts-api-2 gateway
	timeout 180 bash -c 'until curl -fs http://localhost:5095/health/ready >/dev/null; do sleep 2; done'
down-gateway:
	$(C) --profile core --profile services --profile gateway stop gateway accounts-api-2
up-tracing:
	$(C) --profile observability up -d $(UP_BUILD) jaeger prometheus alertmanager alertsink loki alloy grafana
up-infra:
	$(C) --profile core --profile saga up -d eventstore mongo postgres kafka redis minio
up-services:
	$(C) --profile core --profile services up -d $(UP_BUILD)
up-all:
	$(C) --profile core --profile saga up -d
up-checkout:
	$(C) --profile core --profile saga --profile checkout up -d $(UP_BUILD) mongo postgres kafka orders inventory payments invoices notifications antifraud
up-transfers:
	$(C) --profile core --profile saga --profile services --profile transfers up -d $(UP_BUILD) eventstore mongo postgres accounts-api identity transfers bff
k8s-up:
	/bin/bash scripts/k8s-up.sh
k8s-down:
	/bin/bash scripts/k8s-down.sh
k8s-keda:
	/bin/bash scripts/k8s-keda.sh
k8s-keda-proof:
	/bin/bash scripts/k8s-keda-proof.sh
k8s-check:
	/bin/bash scripts/k8s-check.sh
slo-test:
	docker run --rm -v "$$PWD/infra/observability:/o" --entrypoint promtool prom/prometheus:v3.5.0 check rules /o/slo.yml /o/alerts.yml
	docker run --rm -v "$$PWD/infra/observability:/o" --entrypoint promtool prom/prometheus:v3.5.0 test rules /o/tests/slo_test.yml /o/tests/alerts_test.yml /o/tests/alerts_short_outage_test.yml
	docker run --rm -v "$$PWD/infra/observability:/o" --entrypoint amtool prom/alertmanager:v0.28.1 check-config /o/alertmanager.yml
	docker run --rm -v "$$PWD/infra/observability:/o" --entrypoint amtool prom/alertmanager:v0.28.1 config routes test --config.file=/o/alertmanager.yml --verify.receivers=sink-page severity=critical alertname=OutboxStuck job=orders
	docker run --rm -v "$$PWD/infra/observability:/o" --entrypoint amtool prom/alertmanager:v0.28.1 config routes test --config.file=/o/alertmanager.yml --verify.receivers=sink-ticket severity=warning alertname=OutboxBacklogGrowing job=orders
	docker run --rm -v "$$PWD/infra/observability:/o" --entrypoint amtool prom/alertmanager:v0.28.1 config routes test --config.file=/o/alertmanager.yml --verify.receivers=sink-ticket alertname=Unlabelled job=orders
	docker run --rm -v "$$PWD/infra/observability:/o" grafana/loki:3.5.3 -config.file=/o/loki.yml -verify-config
	docker run --rm -v "$$PWD/infra/observability:/o" -e LAB_COMPOSE_PROJECT=lab grafana/alloy:v1.9.1 fmt /o/alloy.alloy > /dev/null
bicep-check:
	scripts/bicep-check.sh
.PHONY: fetch-release-test
fetch-release-test:
	bash tests/Scripts/fetch-release.test.sh
.PHONY: resolve-release-test
resolve-release-test:
	bash tests/Scripts/resolve-release.test.sh
.PHONY: verify-signatures-test
verify-signatures-test:
	bash tests/Scripts/verify-signatures.test.sh
hooks:
	git config core.hooksPath .githooks
	@echo "pre-commit hook active"
secret-scan:
	scripts/secret-scan.sh --all

.PHONY: guardrails guards-test pci-scope actionlint workflow-hygiene compose-check docs-check error-catalog error-catalog-check
guardrails:
	scripts/secret-scan.sh --all
	python3 scripts/ci-test-coverage.py
	scripts/actionlint.sh
	python3 scripts/workflow-hygiene.py
	python3 scripts/cd-guard.py
	scripts/compose-check.sh
	scripts/docs-check.sh
	$(MAKE) error-catalog-check
	$(MAKE) pci-scope
error-catalog:
	python3 scripts/error-catalog.py
error-catalog-check:
	python3 scripts/error-catalog.py --check
	python3 tests/Scripts/test_error_catalog.py
guards-test:
	python3 tests/Scripts/ci-guards.test.py
pci-scope:
	python3 scripts/pci-scope.py
	python3 tests/Scripts/test_pci_scope.py
actionlint:
	scripts/actionlint.sh
workflow-hygiene:
	python3 scripts/workflow-hygiene.py
compose-check:
	scripts/compose-check.sh
docs-check:
	scripts/docs-check.sh

up-agents:
	$(C) --profile core --profile saga --profile ledger --profile agents up -d $(UP_BUILD) eventstore postgres fakebank ledger agenttools
up-servicebus:
	$(C) --profile core --profile saga --profile checkout up -d $(UP_BUILD) fakeservicebus
up-ledger:
	$(C) --profile core --profile saga --profile ledger up -d $(UP_BUILD) eventstore postgres fakebank ledger
reconcile-internal:
	$(C) --profile core --profile saga --profile ledger exec -T ledger dotnet Lab.Ledger.Api.dll reconcile-internal
ledger-verify:
	$(C) --profile core --profile saga --profile ledger exec -T ledger dotnet Lab.Ledger.Api.dll verify
ledger-repair-balances:
	$(C) --profile core --profile saga --profile ledger run --rm -T ledger-migrate repair-balances
ledger-correct-journal:
	@test -n "$(TENANT)" -a -n "$(REF)" -a -n "$(ACCOUNT)" -a -n "$(REASON)" || { echo "usage: make ledger-correct-journal TENANT=uk REF=fund-bia ACCOUNT=uk:wallet:bia:GBP [MORE='fund-bia-2 uk:wallet:bia:GBP'] REASON='incident'"; exit 1; }
	$(C) --profile core --profile saga --profile ledger run --rm -T ledger-migrate correct-journal "$(TENANT)" "$(REF)" "$(ACCOUNT)" $(MORE) "$(REASON)"
ledger-accept-journal:
	@test -n "$(TENANT)" -a -n "$(REF)" -a -n "$(REASON)" || { echo "usage: make ledger-accept-journal TENANT=uk REF=fund-bia REASON='incident and how its money was settled'"; exit 1; }
	$(C) --profile core --profile saga --profile ledger run --rm -T ledger-migrate accept-journal "$(TENANT)" "$(REF)" "$(REASON)"
up-replica:
	./scripts/replica-up.sh
down-checkout:
	$(C) --profile core --profile checkout stop orders inventory payments invoices notifications antifraud
down:
	$(C) --profile core --profile saga --profile checkout --profile services --profile transfers --profile ledger --profile gateway down
logs:
	$(C) --profile core --profile saga logs -f --tail=100
ps:
	$(C) --profile core --profile saga ps
connector:
	curl -s -X POST -H "Content-Type: application/json" --data @infra/debezium/outbox-connector.json http://localhost:8083/connectors
clean:
	$(C) --profile "*" down -v --remove-orphans
test:
	dotnet test EventSourcingLab.sln --filter "Category!=TimingParity"
	$(MAKE) test-timing
test-timing:
	dotnet test tests/Integration/Lab.Identity.IntegrationTests --filter "Category=TimingParity"
test-cdc:
	dotnet test tests/Integration/Lab.Messaging.IntegrationTests --filter Category=Cdc
ledger-model:
	LAB_MODEL_PROFILE=$(PROFILE) LAB_MODEL_SECONDS=$(MODEL_SECONDS) $(if $(SEED),CsCheck_Seed=$(SEED)) dotnet test tests/Unit/Lab.Ledger.Tests --nologo --filter "FullyQualifiedName~LedgerModelPropertyTests.The_ledger_" --logger "console;verbosity=normal"

replay-test:
	dotnet test tests/Unit/Lab.Replay.Tests --nologo

replay-approve:
	REPLAY_APPROVE=1 dotnet test tests/Unit/Lab.Replay.Tests --nologo
	git status --short tests/Unit/Lab.Replay.Tests/golden

replay-record:
	REPLAY_RECORD=1 dotnet test tests/Unit/Lab.Replay.Tests --nologo --filter FullyQualifiedName~CorpusRecorder
	git status --short tests/Unit/Lab.Replay.Tests/corpus

.PHONY: init init-test

init:
	@bash scripts/init-env.sh

init-test:
	bash tests/Scripts/init-env.test.sh

key:
	@openssl rand -base64 32

jwt-key:
	@printf 'es-%s:%s\n' "$$(date +%Y%m%d%H%M)" "$$(openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -outform DER | base64 | tr -d '\n')"

web:
	cd clients/web && npm run dev

web-e2e:
	cd clients/web && npm run e2e
web-e2e-refresh:
	AUTH_SESSION_MINUTES=1 $(C) --profile core --profile services up -d identity bff
	timeout 120 bash -c 'until curl -fs http://localhost:5088/health >/dev/null && curl -fs http://localhost:5094/health >/dev/null; do sleep 2; done'
	set -a; . ./.env; set +a; cd clients/typescript && npm run smoke:bff-refresh && cd ../web && E2E_SHORT_SESSION=1 npx playwright test e2e/refresh.spec.ts --output=/tmp/pw-refresh; status=$$?; cd ../.. && $(C) --profile core --profile services up -d identity; exit $$status

web-test:
	cd clients/web && npm test && npm run test:live

openapi:
	./scripts/openapi.sh

api-breaking:
	python3 scripts/openapi-breaking.py

api-breaking-test:
	python3 -m unittest discover -s tests/scripts -v

demo:
	./scripts/demo.sh

demo-product:
	bash scripts/demo-product.sh

seed:
	./scripts/seed-demo.sh

vps-policy:
	/bin/bash scripts/vps-policy.sh

seed-check:
	python3 scripts/verify-seed-timeline.py

deploy-test:
	bash tests/Scripts/deploy-rollback.test.sh

.PHONY: cd-test
cd-test:
	python3 scripts/cd-guard.py
	bash tests/Scripts/cd-deploy.test.sh

docs-public:
	cd docs-public && { [ -d node_modules ] || npm ci --no-audit --no-fund; } && node build/build.mjs

docs-public-check:
	cd docs-public && { [ -d node_modules ] || npm ci --no-audit --no-fund; } && node build/sources.mjs check && node --test tests/*.test.mjs

docs-public-ack:
	cd docs-public && node build/sources.mjs ack

screenshots:
	cd clients/typescript && { [ -d node_modules ] || npm ci --no-audit --no-fund; }
	cd clients/web && { [ -d node_modules ] || npm ci --no-audit --no-fund; } && npx playwright test -c playwright.captures.config.ts
	cd docs-public && node build/captures.mjs record

screenshots-check:
	cd docs-public && node build/captures.mjs check

docs-study:
	cd docs-site && { [ -d node_modules ] || npm ci --no-audit --no-fund; } && npm start

docs-visual:
	node tools/docs-visual/build.mjs all

docs-visual-check:
	node tools/docs-visual/build.mjs check
	node --test tools/docs-visual/test/render.test.mjs tools/docs-visual/test/contrast.test.mjs
