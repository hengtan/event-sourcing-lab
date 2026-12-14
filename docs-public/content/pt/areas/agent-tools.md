---
title: AgentTools
lead: Um servidor MCP somente leitura que permite a um agente de IA consultar o razão, registrando tudo numa trilha de auditoria.
sources:
  - docs/AGENTES.md
  - docs/EXPLICAR-DIVERGENCIA.md
  - AGENTS.md
  - src/Services/AgentTools
  - src/BuildingBlocks/Lab.AgentTools
---
## Fundamentos

O AgentTools fala MCP sobre HTTP em `POST /mcp` e oferece cinco ferramentas: `get_wallet_balance`, `get_wallet_statement`, `get_trial_balance`, `get_ops_summary` e `explain_divergence`. Cada uma exige o próprio escopo, e todas apenas leem.

A `explain_divergence` explica uma divergência da conciliação. Ela reconstrói o payout dos próprios eventos numa data ou numa revisão do stream, soma o saldo da conta de liquidação até aquela data e junta o lançamento de liquidação ou a falta dele, a linha do banco e a causa provável em linguagem simples, como uma taxa do banco ou um webhook de liquidação que nunca chegou. A causa é uma hipótese baseada em regras, e a resposta diz isso.

Para garantir isso, o leitor do razão passa por um filtro que lança exceção em qualquer método diferente de GET antes de a requisição sair do processo, e um teste de arquitetura lê o IL compilado da `explain_divergence` e do código do Ledger por trás dela e falha se algum caminho alcançar uma escrita.

## Guia de implementação

Quem tem o papel de operador emite o token do agente com `POST /agent-tokens`, informando o agente, o tenant, os escopos e uma duração de no máximo 60 minutos. Como o token tem audiência e papel próprios, os outros serviços o recusam, e o `/mcp`, por sua vez, recusa qualquer token de plataforma.

Nenhuma ferramenta usa tenant de argumento, porque o tenant vem do token, e a `explain_divergence` nega a chamada que traz outro. Ela também recusa mais de 50 eventos ou janela maior que 72 horas, e mascara cliente, destino e id da transferência no banco.

## Eventos

Cada requisição deixa uma entrada de auditoria com quem chamou, o tenant, o método e a ferramenta, os argumentos e o desfecho (`ok`, `denied` ou `error`). Cada entrada guarda o hash da anterior, e o `GET /agent-audit` informa se a cadeia está íntegra. Do resultado da ferramenta, só o tamanho fica registrado.

## Erros e solução de problemas

Uma chamada sem o escopo certo recebe `forbidden` e nunca chega ao razão, e uma chamada sem token, ou com token de plataforma, recebe 401. O serviço nem sobe sem uma chave de assinatura.

## Escopo e limites

O subconjunto de MCP foi escrito à mão e ainda não foi testado com um cliente de terceiros. A cadeia revela edições, mas não as impede. Também não dá para revogar um token antes de ele expirar, e não há limite de taxa para agentes. Os casos de divergência com linha do banco foram testados com um banco roteirizado, não com um banco de verdade, e a checagem pelo IL só segue o código do próprio lab.
