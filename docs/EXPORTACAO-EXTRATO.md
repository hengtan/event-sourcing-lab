# Exportação assíncrona de extrato

Com esta página você pede o extrato de uma conta como arquivo CSV, acompanha o pedido até o arquivo ficar pronto e baixa por uma URL que expira sozinha. Ela também explica por que o trabalho roda fora da requisição, como ele sobrevive a um restart e o que ainda não foi provado.

## Como pedir

O pedido é um `POST /accounts/{id}/statement-exports` com `Idempotency-Key` e um corpo com o intervalo e o formato:

```json
{ "from": "2026-11-01T00:00:00Z", "to": "2026-12-01T00:00:00Z", "format": "csv" }
```

A resposta é 202 com o cabeçalho `Location: /statement-exports/{exportId}` e o job no corpo. Daí em diante você consulta `GET /statement-exports/{exportId}`, que devolve o estado e, quando o arquivo está pronto, uma URL pré-assinada para baixar direto do armazenamento de objetos, sem passar pelo serviço.

O intervalo é semiaberto, ou seja, entram as linhas com instante maior ou igual a `from` e menor que `to`. Se `to` estiver no futuro, o fim é cortado no momento do pedido, e por isso uma nova tentativa do job escreve exatamente as mesmas linhas. O único formato é `csv`; `pdf` e qualquer outro recebem 400 `export.unsupported_format`.

Repetir o pedido com a mesma chave devolve o mesmo job, com o mesmo id. Usar a mesma chave com outro intervalo ou outro formato é 409 `export.idempotency_key_reused`, porque a chave já respondeu por um pedido diferente.

## Estados

| Estado | O que significa |
|---|---|
| `pending` | Gravado e esperando um worker. Também é o estado de um job devolvido para esperar a projeção ou depois de uma falha |
| `running` | Um worker pegou o job e segura um lease |
| `ready` | O arquivo está no bucket. A resposta traz `downloadUrl`, `downloadExpiresAt`, `rows`, `bytes` e `expiresAt` |
| `failed` | Não vai mais rodar. `error.code` diz o motivo: `export.too_many_rows`, `export.too_large`, `export.projection_behind` ou `export.gave_up` |
| `expired` | Passou do prazo de retenção. O bucket já apagou ou vai apagar o arquivo, e a resposta não traz URL |

## Por que fora da requisição, e como o job sobrevive

Montar um extrato longo e gravar num armazenamento externo pode levar mais tempo do que uma requisição deve segurar, e o armazenamento pode estar fora do ar justo naquela hora. Por isso o pedido só grava o job e responde, e um worker faz o resto.

O job vai para a coleção `statement_exports` do Mongo antes da resposta, com índice único em `(TenantId, AccountId, IdempotencyKey)`. Esse índice é o que faz a repetição achar o job que já existe em vez de criar outro. O worker roda em cada réplica do Accounts, ou só na que detém o lease `accounts/statement-exports` quando a eleição de líder está ligada ([ELEICAO-DE-LIDER.md](ELEICAO-DE-LIDER.md)), e pega trabalho com um `FindOneAndUpdate` só, que escolhe o job mais antigo que está `pending` ou `running` com o lease vencido, marca `running`, renova o lease e conta a tentativa. Assim, enquanto o lease vale, dois workers nunca pegam o mesmo job.

Cada passo pode rodar duas vezes sem estrago, já que:

- a chave do objeto é fixa pelo id do job (`statement-exports/{tenant}/{conta}/{exportId}.csv`), então gravar de novo substitui o arquivo, inclusive um pedaço deixado por um worker que caiu no meio;
- o fim do intervalo foi fixado na criação, então a nova tentativa lê as mesmas linhas;
- marcar `ready` só vale para um job que ainda não está `ready`.

Quando o worker cai segurando o job, o lease vence (2 minutos por padrão) e o próximo worker pega o job de novo, com a tentativa contada. Uma falha do armazenamento devolve o job para `pending` com espera crescente. Depois da quinta tentativa o job fica `failed` com `export.gave_up`.

O pedido guarda também a versão da conta lida do stream. O worker só monta o arquivo quando a projeção do extrato chegou a essa versão; antes disso ele devolve o job sem gastar tentativa e volta em meio segundo. Se a projeção não chegar em 5 minutos, o job fica `failed` com `export.projection_behind`. Em outras palavras, o arquivo sempre inclui a escrita que o cliente fez logo antes de pedir.

## O arquivo

O CSV segue a RFC 4180, com CRLF entre as linhas e UTF-8 sem BOM. As colunas são `occurred_at`, `entry_id`, `kind`, `event_type`, `reference`, `merchant`, `counterparty_account_id`, `amount`, `balance_after` e `currency`. O `entry_id` é o mesmo id estável do extrato e do diário, e `balance_after` é o saldo depois daquela linha, somando também as linhas anteriores ao intervalo.

Os valores passam pelo objeto `Money` (veja [DINHEIRO.md](DINHEIRO.md)), por isso saem com exatamente as casas da moeda: `100.00` em BRL, `1500` em JPY, `1.500` em KWD. Um valor com mais casas do que a moeda permite é recusado, nunca arredondado.

Referência e estabelecimento vêm de quem fez a operação, então um texto como `=HYPERLINK(...)` seria uma fórmula ao abrir o arquivo numa planilha. Toda célula de texto que começa com `=`, `+`, `-`, `@`, tab, CR, LF ou a versão de largura cheia de um dos quatro primeiros sinais ganha um apóstrofo na frente, e a célula que tem vírgula, aspas ou quebra de linha vai entre aspas, com as aspas internas dobradas. Os valores monetários são escritos pelo próprio serviço, nunca copiados do pedido, e por isso um `-25.50` continua sendo número.

## Limites

| Limite | Padrão | Configuração | Quando passa |
|---|---|---|---|
| Linhas por arquivo | 10.000 | `Exports:MaxRows` | 422 `export.too_many_rows` no pedido, ou `failed` com o mesmo código se o worker contar mais |
| Tamanho do arquivo | 5 MiB | `Exports:MaxBytes` | `failed` com `export.too_large` |
| Intervalo | 366 dias | `Exports:MaxRangeDays` | 400 `export.range_too_long` |
| Vida da URL | 300 s | `Exports:UrlTtlSeconds` | a URL deixa de funcionar; peça de novo o `GET` |
| Retenção | 7 dias | `Exports:RetentionDays` | o job passa a `expired` e o bucket apaga o objeto |

O limite de linhas é conferido já no pedido, contra o extrato lido na versão atual da conta com a espera do read-your-writes ([CACHE-QUENTE.md](CACHE-QUENTE.md)), para que quem acabou de escrever receba a recusa na hora. O worker confere de novo, porque essa espera tem teto e pode acabar antes da projeção. O arquivo é montado em memória, e o teto de 5 MiB existe por isso.

## Quem vê o quê

O pedido e a consulta seguem o mesmo escopo da conta: o tenant do token precisa ser o da conta, e quem pede precisa ser o titular, a equipe daquele tenant ou um serviço. Ao contrário das outras rotas da conta, que respondem 403 para a conta de outro cliente, aqui a conta de outro cliente e a de outro tenant recebem 404 `aggregate.not_found`, e um job de outra pessoa recebe 404 `export.not_found`. Assim um id adivinhado não confirma nem que existe.

## URL pré-assinada e retenção

A URL é assinada com SigV4 pelo próprio serviço, sem chamada ao armazenamento, e vale por `Exports:UrlTtlSeconds`, nunca além do fim da retenção. Cada `GET` do job assina uma URL nova. O download vem com `Content-Disposition: attachment` e um nome como `statement-{conta}-{de}-{até}.csv`.

A assinatura cobre o host, por isso o serviço tem dois endereços: `ObjectStore:Endpoint`, por onde ele grava (`http://minio:9000` dentro do Compose), e `ObjectStore:PublicEndpoint`, por onde o cliente baixa (`http://localhost:9000` na máquina local).

Na primeira vez que o worker sobe, ele cria o bucket se faltar e grava uma regra de ciclo de vida, `expire-statement-exports`, que expira tudo sob `statement-exports/` depois de `Exports:RetentionDays` dias. Quem apaga é o armazenamento, não o serviço. Do lado da API, o job passa a `expired` quando a retenção acaba, mesmo que o objeto ainda não tenha sido removido, já que o MinIO e o S3 varrem as regras em lote e não no segundo exato.

## Configuração

| Variável no Compose | Chave | Para quê |
|---|---|---|
| `MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD` | `ObjectStore:AccessKey`, `ObjectStore:SecretKey` | Credenciais do MinIO. O `.env.example` traz valores locais de exemplo, como os do Postgres; em qualquer outro lugar use os seus |
| `EXPORTS_PUBLIC_ENDPOINT` | `ObjectStore:PublicEndpoint` | Host da URL pré-assinada |
| `EXPORTS_BUCKET` | `ObjectStore:Bucket` | Bucket, `lab-statement-exports` por padrão |
| `EXPORTS_RETENTION_DAYS`, `EXPORTS_URL_TTL_SECONDS`, `EXPORTS_MAX_ROWS` | `Exports:*` | Limites acima |

Sem `ObjectStore:Endpoint` as duas rotas respondem 503 `export.unavailable` e o worker não sobe. Sem Mongo, os jobs ficam em memória e não sobrevivem a um restart.

## Como foi provado

- `tests/Unit/Lab.Accounts.Tests/StatementExportTests.cs` tem 30 casos. `StatementCsvTests` cobre o cabeçalho, os valores e o saldo com o expoente de BRL, JPY e KWD, o intervalo semiaberto com o saldo das linhas anteriores, a recusa de um valor fino demais e 15 casos de célula (fórmulas com `=`, `+`, `-`, `@`, tab, CR e largura cheia, aspas, vírgula, quebra de linha e texto comum). `StatementExportTests` cobre a idempotência e o conflito de chave, as recusas do pedido, o lease de um worker morto, a projeção atrasada que não gasta tentativa, a desistência depois da última tentativa, o teto de bytes, a recontagem do worker que recusa um intervalo que cresceu além do limite de linhas e o estado `expired` com a URL que nunca passa da retenção.
- `tests/Integration/Lab.Accounts.IntegrationTests/StatementExportTests.cs` tem 5 testes contra EventStoreDB, Mongo e MinIO reais, cada um com banco, bucket e tenants próprios:
  - o fluxo inteiro, do 202 ao download pela URL, com o conteúdo conferido linha a linha (fórmula neutralizada, vírgula entre aspas, `-25.50` e `124.45`), a repetição da chave e o 409 da chave reaproveitada, e a regra de ciclo de vida lida de volta do bucket;
  - a URL com vida de 2 s, que baixa na hora, recebe 403 do MinIO depois de 4 s e é trocada por uma nova no `GET` seguinte;
  - o restart: um host sem worker aceita dois jobs, um deles é pego como um worker que morre no meio e deixa meio arquivo no bucket, o host é descartado, e o próximo host termina os dois, o pendente com 1 tentativa e o abandonado com 2, com o CSV completo nos dois;
  - o isolamento: outro cliente do mesmo tenant e um cliente de outro tenant recebem 404 no pedido e na consulta;
  - o limite de linhas (422, com a projeção já em dia antes do pedido), o formato `pdf` (400) e a falta de `Idempotency-Key` (400).
- O smoke do client tipado (`clients/typescript/src/smoke.ts`) chama as duas rotas contra os serviços do Compose e baixa o CSV pela URL.

## O que não está provado

- Ninguém viu o MinIO apagar um arquivo. O teste confere que a regra de ciclo de vida está no bucket, não que a expiração acontece, porque ela conta em dias.
- Duas réplicas disputando a mesma fila não foram testadas ao mesmo tempo. A troca de dono foi provada em sequência, com o lease vencido, e a garantia de um dono só por vez vem do `FindOneAndUpdate`, não de um teste de corrida.
- O volume não foi medido. Os testes usam poucas linhas, e o teto de 10.000 linhas e 5 MiB é uma escolha, não uma medida.
- A demo pública na VPS e os manifestos do Kubernetes não têm armazenamento de objetos, então lá as duas rotas respondem 503. O console web também não tem botão de exportar.
- Não há PDF, não há criptografia no servidor configurada no bucket e todos os tenants dividem um bucket, separados só pelo prefixo da chave.
- O MinIO do Compose é a imagem `bitnamilegacy/minio`, congelada numa versão de 2025, porque a imagem oficial deixou de ser publicada no Docker Hub. Serve para o laboratório, não para produção.
