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
Um agente que edita este repositório segue o `AGENTS.md`: como compilar e testar, regras de dinheiro, segurança e estilo, e quando parar e perguntar. Testes de arquitetura e uma varredura de segredos, no gancho de pré-commit e no CI, transformam essas regras em verificações.

Um agente que lê o sistema em execução usa um servidor MCP com quatro ferramentas somente leitura. Os tokens têm escopo, duram no máximo 60 minutos e carregam o tenant, então nenhuma ferramenta recebe tenant como argumento.

Toda chamada vai para um registro de auditoria encadeado por hash: quem, qual ferramenta e qual desfecho. O resultado em si não é guardado.
