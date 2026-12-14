---
title: Engenharia assistida por IA
short: Engenharia assistida por IA
lead: Regras que quebram o build e um servidor de ferramentas somente leitura, com trilha de auditoria.
icon: agent
diagram: agent-guardrails
sources:
  - AGENTS.md
  - docs/AGENTES.md
  - docs/REVIEW-RULES.md
  - docs/diagramas/fontes/agent-guardrails.json
links:
  - AgentTools | area:agent-tools
  - Decisão: ferramentas de agente somente leitura | decision:agent-tools
---
Todo agente que edita este repositório segue o `AGENTS.md`, que explica como compilar e testar, define as regras de dinheiro, de segurança e de estilo e diz quando parar e perguntar. Testes de arquitetura e uma varredura de segredos, no gancho de pré-commit e no CI, transformam essas regras em verificações automáticas.

Já o agente que lê o sistema em execução usa um servidor MCP com cinco ferramentas somente leitura, e uma delas explica uma divergência da conciliação com o payout reconstruído no momento em que ela apareceu. Os tokens têm escopo, duram no máximo 60 minutos e carregam o tenant, por isso nenhuma ferramenta recebe tenant como argumento.

Cada chamada entra num registro de auditoria encadeado por hash, com quem chamou, qual ferramenta e qual foi o desfecho. O resultado em si não é guardado.
