---
title: AgentTools
lead: Um servidor MCP somente leitura que permite a um agente de IA consultar o razão, registrando tudo numa trilha de auditoria.
sources:
  - docs/AGENTES.md
  - AGENTS.md
  - src/Services/AgentTools
---
## Fundamentos

O AgentTools fala MCP sobre HTTP em `POST /mcp` e oferece quatro ferramentas: `get_wallet_balance`, `get_wallet_statement`, `get_trial_balance` e `get_ops_summary`. Cada uma exige o próprio escopo, e todas apenas leem.

Para garantir isso, o leitor do razão passa por um filtro que lança exceção em qualquer método diferente de GET antes de a requisição sair do processo.

## Guia de implementação

Quem tem o papel de operador emite o token do agente com `POST /agent-tokens`, informando o agente, o tenant, os escopos e uma duração de no máximo 60 minutos. Como o token tem audiência e papel próprios, os outros serviços o recusam, e o `/mcp`, por sua vez, recusa qualquer token de plataforma.

Nenhuma ferramenta recebe tenant como argumento, porque o tenant vem do token.

## Eventos

Cada requisição deixa uma entrada de auditoria com quem chamou, o tenant, o método e a ferramenta, os argumentos e o desfecho (`ok`, `denied` ou `error`). Cada entrada guarda o hash da anterior, e o `GET /agent-audit` informa se a cadeia está íntegra. Do resultado da ferramenta, só o tamanho fica registrado.

## Erros e solução de problemas

Uma chamada sem o escopo certo recebe `forbidden` e nunca chega ao razão, e uma chamada sem token, ou com token de plataforma, recebe 401. O serviço nem sobe sem uma chave de assinatura.

## Escopo e limites

O subconjunto de MCP foi escrito à mão e ainda não foi testado com um cliente de terceiros. A cadeia revela edições, mas não as impede. Também não dá para revogar um token antes de ele expirar, e não há limite de taxa para agentes.
