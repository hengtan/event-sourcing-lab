---
title: AgentTools
lead: Um servidor MCP somente leitura que deixa um agente de IA consultar o razão, e deixa uma trilha de auditoria.
sources:
  - docs/AGENTES.md
  - AGENTS.md
  - src/Services/AgentTools
---
## Fundamentos

O AgentTools fala MCP sobre HTTP em `POST /mcp`. Oferece quatro ferramentas: `get_wallet_balance`, `get_wallet_statement`, `get_trial_balance` e `get_ops_summary`. Cada uma exige o seu escopo, e todas só leem.

O leitor do razão passa por um filtro que lança exceção em qualquer método diferente de GET, antes de a requisição sair do processo.

## Guia de implementação

Uma pessoa com o papel de operador emite o token do agente com `POST /agent-tokens`, informando o agente, o tenant, os escopos e uma duração de no máximo 60 minutos. O token tem audiência e papel próprios, então os outros serviços o recusam, e o `/mcp` recusa todo token de plataforma.

Nenhuma ferramenta recebe tenant como argumento. O tenant vem do token.

## Eventos

Toda requisição deixa uma entrada de auditoria: quem, qual tenant, qual método e ferramenta, quais argumentos e qual desfecho (`ok`, `denied` ou `error`). Cada entrada guarda o hash da anterior, e `GET /agent-audit` informa se a cadeia está íntegra. O resultado da ferramenta não é guardado, só o tamanho.

## Erros e solução de problemas

Uma chamada sem o escopo responde `forbidden` e nunca chega ao razão. Uma chamada sem token, ou com token de plataforma, responde 401. O serviço se recusa a subir sem uma chave de assinatura.

## Escopo e limites

O subconjunto de MCP foi escrito à mão e não foi testado com um cliente de terceiros. A cadeia revela edições, mas não as impede. Os tokens não podem ser revogados antes de expirar, e não há limite de taxa para agentes.
