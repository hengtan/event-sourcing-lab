.PHONY: up up-services up-all test down logs ps connector clean
C=docker compose -f infra/docker-compose.yml --env-file .env

up:
	$(C) --profile core up -d
up-services:
	$(C) --profile core --profile services up -d --build
up-all:
	$(C) --profile core --profile saga up -d
down:
	$(C) --profile core --profile saga down
logs:
	$(C) --profile core --profile saga logs -f --tail=100
ps:
	$(C) --profile core --profile saga ps
connector:
	curl -s -X POST -H "Content-Type: application/json" --data @infra/debezium/outbox-connector.json http://localhost:8083/connectors
clean:
	$(C) --profile core --profile saga down -v
test:
	dotnet test EventSourcingLab.sln
