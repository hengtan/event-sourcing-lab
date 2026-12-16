# Regras de revisão

Esta é a lista que um revisor, seja gente ou agente, aplica a toda mudança. Cada item dá para conferir olhando o diff ou rodando um comando, e a lista complementa o `AGENTS.md`.

## Bloqueia a mudança

| # | Regra | Como verificar |
|---|---|---|
| 1 | Saldo, tarifa ou valor em `double`, `float` ou `decimal` | procure nos tipos tocados, porque valores são `long` em unidade menor |
| 2 | Endpoint que escreve sem `Idempotency-Key` | a rota tem `RequiresIdempotencyKey()`, e o contrato falha em `make audit` |
| 3 | Consulta ou comando sem tenant | o tenant vem do token, nunca do corpo, e o filtro está na consulta |
| 4 | Lançamento que não soma zero, ou `UPDATE` e `DELETE` em tabela do razão | o gatilho do Postgres recusa, e o teste do `Journal` cobre o caso |
| 5 | Segredo, chave ou token em arquivo versionado | `scripts/secret-scan.sh --all` |
| 6 | Log ou atributo de trace com e-mail, documento, token ou saldo | leia no diff os `ILogger` e as `Activity.SetTag` |
| 7 | Ferramenta de agente que escreve, que não tem escopo ou que não é auditada | em `Lab.AgentTools`, o nome começa com `get_`, o escopo é declarado e a chamada passa por `McpServer` |
| 8 | Dependência nova entre camadas | `dotnet test tests/Architecture` |
| 9 | Aviso suprimido (`#pragma`, `NoWarn`, `SuppressMessage`) sem justificativa em `docs/` | procure no diff |
| 10 | Contrato OpenAPI ou client gerado editado à mão | `make openapi && git diff --exit-code contracts clients` |

## Pede justificativa

Estes casos não barram a mudança sozinhos, mas quem os introduz precisa explicar por quê:

- Retry sem limite, sem espera crescente ou sem separar o que é transitório do que não é.
- Chamada a provedor externo sem idempotência do lado do provedor ou sem tratar a resposta duplicada.
- Evento publicado fora do outbox, ou escrita em dois lugares sem o outbox no meio.
- Teste que passa porque a asserção foi apagada, o tempo limite aumentou ou o caso foi pulado.
- Código novo sem teste, ou teste que só repete a implementação.
- Mudança no formato de um evento já gravado sem upcaster.

## Como revisar uma mudança escrita por agente

1. Rode o build e os testes você mesmo. Não aceite um "passou" sem ver a saída.
2. Quebre de propósito a regra que a mudança diz proteger e veja o teste falhar, já que um teste que não falha com a regra quebrada não prova nada.
3. Confira o que o agente não contou: arquivos tocados fora do pedido, testes removidos, `NoWarn` novo.
4. Leia a lista "o que não está provado" do doc que a mudança atualiza. Se ela não existe, a mudança ainda não está documentada.
5. Numa reescrita de prosa em inglês, rode `node docs-public/build/english.mjs facts origin/main`, que compara com o `git merge-base` do branch e de `origin/main`, então o que entrou no `main` depois não aparece como perda. Reescrever muda só a frase, então nenhum número, trecho de código, alvo de link, id de título ou fonte pode ter sumido ou mudado.
