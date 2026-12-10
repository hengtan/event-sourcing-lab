# Regras de revisão

A lista que um revisor, humano ou agente, aplica a toda mudança. Cada item é verificável olhando o diff ou rodando um comando. Complementa o `AGENTS.md`.

## Bloqueia a mudança

| # | Regra | Como verificar |
|---|---|---|
| 1 | Saldo, tarifa ou valor em `double`, `float` ou `decimal` | procurar nos tipos tocados; valores são `long` em unidade menor |
| 2 | Endpoint que escreve sem `Idempotency-Key` | `RequiresIdempotencyKey()` na rota; o contrato falha em `make audit` |
| 3 | Consulta ou comando sem tenant | o tenant vem do token, nunca do corpo; o filtro está na consulta |
| 4 | Lançamento que não soma zero, ou `UPDATE` e `DELETE` em tabela do razão | o gatilho do Postgres recusa; o teste do `Journal` cobre |
| 5 | Segredo, chave ou token em arquivo versionado | `scripts/secret-scan.sh --all` |
| 6 | Log ou atributo de trace com e-mail, documento, token ou saldo | ler o diff dos `ILogger` e das `Activity.SetTag` |
| 7 | Ferramenta de agente que escreve, ou sem escopo, ou sem auditoria | `Lab.AgentTools`: nome começa com `get_`, escopo declarado, chamada passa por `McpServer` |
| 8 | Dependência nova entre camadas | `dotnet test tests/Architecture` |
| 9 | Aviso suprimido (`#pragma`, `NoWarn`, `SuppressMessage`) sem justificativa em `docs/` | procurar no diff |
| 10 | Contrato OpenAPI ou client gerado editado à mão | `make openapi && git diff --exit-code contracts clients` |

## Pede justificativa

- Retry sem limite, sem espera crescente ou sem classificar o que é transitório.
- Chamada a provedor externo sem idempotência no provedor ou sem tratar a resposta duplicada.
- Evento publicado fora do outbox, ou escrita em dois lugares sem o outbox no meio.
- Teste que passa apagando a asserção, aumentando o tempo limite ou pulando o caso.
- Código novo sem teste, ou teste que só repete a implementação.
- Mudança de formato de evento já gravado sem upcaster.

## Como revisar uma mudança escrita por agente

1. Rode o build e os testes você mesmo. Não aceite "passou" sem a saída.
2. Quebre de propósito a regra que a mudança diz proteger e veja o teste falhar. Teste que não falha com a regra quebrada não prova nada.
3. Confira o que o agente não disse: arquivos tocados fora do pedido, testes removidos, `NoWarn` novo.
4. Leia a lista "o que não está provado" do doc que a mudança atualiza. Se não existe, a mudança ainda não está documentada.
