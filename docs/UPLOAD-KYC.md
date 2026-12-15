# Upload retomável de documento KYC

Com esta página você envia um documento de KYC (frente e verso do documento de identidade, comprovante de endereço ou selfie) direto para o armazenamento de objetos, em partes, retoma o envio depois de uma queda sem mandar de novo o que já chegou e acompanha o documento até ele ser verificado ou recusado. Ela também explica por que os bytes nunca passam pelo serviço, como cada passo aguenta ser repetido e o que ainda não foi provado.

O desenho segue o que o Google Drive e o YouTube fazem com upload retomável: o cliente primeiro pede uma sessão de upload, o servidor guarda os metadados e devolve para onde mandar os bytes, e a sessão sabe responder quanto já chegou. A diferença é que aqui o destino é um multipart upload do S3, então "quanto já chegou" é a lista de partes que o bucket já guarda.

## O fluxo

O cliente abre a sessão com um `POST /kyc-documents`, com `Idempotency-Key` e o tamanho exato do arquivo:

```json
{ "holderId": "…", "kind": "proof-of-address", "fileName": "comprovante.pdf", "contentType": "application/pdf", "sizeBytes": 11534459 }
```

A resposta é 201 com `Location: /kyc-documents/{documentId}`. O corpo diz como o arquivo foi cortado (`partSize`, `partCount`) e traz, para cada parte, uma URL pré-assinada de `PUT` com o tamanho exato que ela deve ter. Esse tamanho entra na assinatura como `Content-Length`, por isso o bucket recusa um corpo maior ou menor em vez de guardá-lo até a janela fechar. Toda parte tem `partSize` bytes, menos a última, que leva o resto. O cliente manda cada parte direto para o bucket, em qualquer ordem e em paralelo se quiser.

Se a conexão cair no meio, o cliente pergunta `GET /kyc-documents/{documentId}/upload`. O serviço lista no bucket as partes que já chegaram (`uploadedParts`, com número, tamanho e ETag) e devolve uma URL nova só para as que faltam (`pendingParts`). Uma parte que chegou com tamanho diferente do planejado conta como faltando, e mandar de novo o mesmo número substitui a anterior. Por isso retomar é sempre a mesma pergunta, não importa onde o envio parou.

Quando não falta nada, o cliente chama `POST /kyc-documents/{documentId}/complete`. O serviço confere de novo no bucket que todas as partes estão lá com o tamanho certo, junta as partes no objeto final, confere o tamanho do objeto e move o documento para `pending`. A resposta é 202, já que a verificação ainda vai acontecer. Se faltar alguma parte, a resposta é 409 `kyc.upload_incomplete` com os números que faltam.

Depois disso, `GET /kyc-documents/{documentId}` responde o estado. Só um documento `verified` traz `downloadUrl`, uma URL pré-assinada de `GET` que vale 60 segundos por padrão; para baixar de novo depois disso, basta perguntar outra vez.

## Estados

| Estado | O que significa |
|---|---|
| `uploading` | A sessão está aberta e o bucket guarda um multipart upload para ela |
| `pending` | As partes foram juntadas e o documento espera o worker de verificação. Também é o estado de um documento devolvido depois de uma falha na verificação |
| `scanning` | Um worker pegou o documento e segura um lease |
| `verified` | A verificação passou. Só aqui existe URL de download |
| `rejected` | A verificação recusou e o objeto foi apagado do bucket. `rejection.code` diz o motivo: `kyc.content_mismatch`, `kyc.malware_detected`, `kyc.size_mismatch` ou `kyc.scan_gave_up` |
| `expired` | A janela de upload fechou antes do `complete`. O multipart foi abortado no bucket |

As transições permitidas estão em `KycDocumentStateMachine`: `uploading` vai para `pending` ou `expired`, `pending` vai para `scanning`, e `scanning` vai para `verified`, `rejected` ou de volta para `pending`. Os três estados finais não saem do lugar.

## Por que os bytes não passam pelo serviço

Um documento de 20 MiB atravessando a API ocuparia uma conexão e memória do serviço pelo tempo inteiro do envio, e um cliente com rede ruim seguraria esse custo por minutos. Com a URL pré-assinada, o serviço só assina e o bucket recebe os bytes. A credencial do bucket fica no serviço: a URL carrega só a assinatura, que vale para aquela chave, aquele upload, aquele número de parte, aquele tamanho e por um tempo curto (15 minutos por padrão, e nunca além do fim da janela de upload). O id do multipart upload também não sai do serviço, porque o cliente não precisa dele.

## Como cada passo aguenta ser repetido

Abrir a sessão é idempotente pela `Idempotency-Key`. A mesma chave com o mesmo arquivo devolve o mesmo documento e não abre outro multipart; a mesma chave com outro arquivo (outro tipo, tamanho, nome ou tipo de conteúdo) é 409 `kyc.idempotency_key_reused`.

A ordem de abertura é: a linha é gravada primeiro, já com a chave do objeto, e o multipart é aberto no bucket depois. Assim, a cota e a `Idempotency-Key` se resolvem antes de o bucket ser tocado, e uma abertura recusada não deixa nada para trás. Se o serviço cair entre um passo e outro, sobra uma linha em `uploading` sem multipart. A nova tentativa com a mesma chave, ou a retomada, abre o multipart nessa hora e o grava na linha com um `UPDATE … WHERE upload_id = ''`; se duas requisições correrem juntas, a que perde aborta o próprio multipart e fica com o da vencedora. E se o serviço cair depois de abrir o multipart mas antes de gravá-lo, esse multipart continua preso a uma chave que pertence a uma linha, e o worker o aborta quando a linha expira.

Completar duas vezes é inofensivo. Um documento que já saiu de `uploading` volta como está. E se o bucket já tiver juntado as partes mas o serviço caiu antes de gravar a linha, a segunda chamada não acha mais o multipart, vê que o objeto existe com o tamanho declarado e move o documento para `pending` do mesmo jeito.

Toda mudança de estado no Postgres é um `UPDATE` cujo `WHERE` nomeia o estado de origem, e por isso uma mudança repetida ou atrasada não acha linha para mudar. Na verificação, o `WHERE` nomeia também o número da tentativa que o worker segura. Assim, um worker que travou além do lease e perdeu o documento para outro não consegue sobrescrever a decisão do que assumiu.

## A verificação

Um worker roda em cada réplica do Accounts e faz duas coisas a cada volta. Primeiro, fecha os uploads cuja janela venceu (24 horas por padrão): lista no bucket todos os multipart abertos para a chave daquela linha, inclusive um que nunca chegou a ser gravado nela, aborta cada um e move a linha para `expired`. A limpeza fica com o worker, e não com o ciclo de vida do bucket, porque o MinIO recusa a regra `AbortIncompleteMultipartUpload`: ao tentar gravá-la, o MinIO da mesma imagem do Compose respondeu "The XML you provided was not well-formed". A listagem é sempre pela chave exata porque, no mesmo MinIO, listar os multipart por um prefixo que não é uma chave inteira voltou vazio com uploads ainda abertos. Se o objeto já existir com o tamanho certo, porque o `complete` caiu no meio, o documento vai para `pending` em vez de expirar. Depois, pega um documento `pending` com um `UPDATE … WHERE id = (SELECT … FOR UPDATE SKIP LOCKED)`, marca `scanning`, renova o lease e conta a tentativa.

A verificação em si é falsa, e o nome diz isso: `FakeKycDocumentScanner`. Ela lê os primeiros 64 KiB do objeto e recusa um arquivo cujos bytes iniciais não batem com o tipo declarado (`%PDF-` para PDF, a assinatura de 8 bytes do PNG, `FF D8 FF` para JPEG) e um arquivo que traz a assinatura de teste EICAR, que todo antivírus real marca. Antes disso, o worker confere que o objeto tem o tamanho declarado. Quando a decisão é recusar, o worker apaga o objeto do bucket logo depois de gravá-la, já que o documento recusado devolve a vaga da cota e não faria sentido os bytes continuarem ocupando espaço. Se esse apagamento falhar, a falha vai para o log e a linha continua `rejected`, porque a decisão já é final.

Uma falha ao ler o bucket devolve o documento para `pending`, com espera que cresce a cada tentativa. Quando as tentativas acabam (5 por padrão), o documento é recusado com `kyc.scan_gave_up`. A verificação falha fechada, ou seja, um documento que nunca pôde ser lido nunca vira `verified`.

## Limites e cota

| Limite | Padrão | Erro |
|---|---|---|
| Tamanho máximo do documento | 20 MiB | 400 `kyc.too_large` |
| Tamanho mínimo | 1 byte | 400 `kyc.empty` |
| Tipos de conteúdo | `application/pdf`, `image/jpeg`, `image/png` | 400 `kyc.unsupported_content_type` |
| Tipos de documento | `identity-front`, `identity-back`, `proof-of-address`, `selfie` | 400 `kyc.unsupported_kind` |
| Nome do arquivo | 1 a 120 caracteres, sem caractere de controle nem barra | 400 `kyc.invalid_file_name` |
| Documentos por cliente | 10 | 422 `kyc.quota_exceeded` |
| Bytes por cliente | 100 MiB | 422 `kyc.quota_exceeded` |

A cota é por tenant e cliente e conta os documentos que ainda ocupam espaço: `uploading`, `pending`, `scanning` e `verified`. Um documento recusado ou expirado libera a vaga. No Postgres, a conferência da cota e a gravação rodam na mesma transação, que antes pega um advisory lock do cliente (`pg_advisory_xact_lock(hashtextextended('kyc:{tenant}:{cliente}', 0))`). Isso serializa as aberturas simultâneas do mesmo cliente e de mais ninguém, e é o que impede duas requisições paralelas de passar juntas pela cota.

O tamanho de parte é 5 MiB, que é o mínimo que o S3 aceita para uma parte que não é a última. A configuração recusa na partida um valor menor, e recusa também um `Kyc:MaxBytes` que exigiria mais de 10.000 partes, o máximo que o S3 aceita num multipart.

## Quem vê o quê

Um cliente só abre sessão para si mesmo, por isso o token de outro cliente recebe 403 `kyc.forbidden`. Ler, retomar e completar um documento de outro cliente ou de outro tenant responde 404 `kyc.not_found`, igual a um id que não existe, para que um id alheio não confirme nada. Operador e admin do mesmo tenant podem ler o documento e baixar o verificado, mas não retomam nem completam o upload de um cliente.

O nome do arquivo que vai no `Content-Disposition` do download passa por `KycDocuments.SafeFileName`, que deixa só letras e dígitos ASCII, ponto, hífen e sublinhado. O nome original fica guardado na linha.

## Configuração

O KYC usa o mesmo armazenamento de objetos da exportação de extrato (`ObjectStore:Endpoint`, `ObjectStore:PublicEndpoint`, `ObjectStore:AccessKey`, `ObjectStore:SecretKey`, `ObjectStore:Region`), mas num bucket próprio, `ObjectStore:KycBucket` (padrão `lab-kyc-documents`). O bucket é separado porque o ciclo de vida é outro: o arquivo de exportação expira em dias, enquanto o documento de KYC fica, e só o multipart abandonado é apagado, pelo worker. O bucket é criado no primeiro upload, porque uma réplica que não roda worker também abre sessões, e de novo quando o worker começa.

`Kyc:ConnectionString` guarda as linhas no Postgres; sem ela, elas ficam em memória e somem num restart. Sem armazenamento de objetos, os endpoints respondem 503 `kyc.unavailable`. O resto é ajustável: `Kyc:MaxBytes`, `Kyc:PartSizeBytes`, `Kyc:MaxDocumentsPerCustomer`, `Kyc:MaxBytesPerCustomer`, `Kyc:PartUrlTtlSeconds`, `Kyc:DownloadUrlTtlSeconds`, `Kyc:UploadWindowSeconds`, `Kyc:ScanLeaseSeconds`, `Kyc:MaxScanAttempts`, `Kyc:PollMilliseconds` e `Kyc:Worker:Enabled`.

Hoje nada disso está ligado no Compose nem na demo pública: o código existe e os testes sobem o próprio MinIO e o próprio Postgres.

## Como foi provado

Os testes de unidade em `tests/Unit/Lab.Accounts.Tests/KycDocumentTests.cs` rodam o serviço e o worker contra um armazenamento falso em memória. Eles cobrem o corte em partes, a parte com tamanho errado contando como faltando, a tabela de transições permitidas e proibidas, cada limite, a abertura repetida, a retomada que assina só o que falta, a URL de parte que não passa do fim da janela, o `complete` incompleto e o repetido, o `complete` que o bucket terminou antes de uma queda, a cota por documentos e por bytes, a abertura recusada que não toca o bucket, a verificação aprovada e as duas recusas, com o objeto recusado apagado do bucket e o verificado mantido, a recusa que continua final quando o apagamento falha, a falha que vira `kyc.scan_gave_up`, o worker atrasado que não sobrescreve a decisão, o upload abandonado que expira e libera a cota, a linha que ficou sem multipart numa queda e ganha um na nova tentativa e a expiração que aborta também o multipart nunca gravado na linha.

Os testes de integração rodam com Testcontainers, que sobe um MinIO (a mesma imagem do Compose) e um Postgres 16 em portas escolhidas pelo Docker, com credenciais aleatórias a cada execução. `KycUploadTests.cs` sobe a API num host de teste e manda as partes de verdade pelas URLs pré-assinadas: um arquivo de 11 MiB em 3 partes com a do meio faltando, a retomada, o `complete`, a verificação e o download conferido por SHA-256; a abertura repetida que deixa um multipart só no bucket; 404 para outro cliente, para o mesmo cliente em outro tenant e para staff de outro tenant, e leitura permitida para staff do mesmo tenant; as duas recusas, com o objeto de cada uma apagado do bucket; a URL de parte que o MinIO recusa quando o corpo tem um byte a mais ou a menos; limites e cota, com a abertura recusada sem multipart no bucket; a URL de download que vence e a nova que funciona; o upload abandonado que expira, com o multipart abortado e a URL de parte recusada, já que ela venceu junto com a janela; uma abertura que morreu depois de abrir o multipart e antes de gravá-lo, cujo multipart é abortado quando a linha expira; e o documento pego por um worker que morreu, verificado pelo próximo host depois do lease.

`KycOptionsTests.cs` confere que a configuração recusa na partida uma parte menor que 5 MiB e um tamanho máximo que passaria de 10.000 partes.

`KycDocumentStoreTests.cs` roda o mesmo contrato contra o store em memória e o do Postgres: 20 aberturas simultâneas contra uma cota de 3 criam exatamente 3, 10 aberturas simultâneas com a mesma chave gravam uma linha só, 20 workers simultâneos pegam cada documento pendente exatamente uma vez, uma decisão exige a tentativa que segura o lease e um estado final não se move, e de 10 tentativas simultâneas de gravar o multipart numa linha sem ele, só uma vence.

## O que ainda não foi provado

- A verificação é falsa. Ela não detecta malware real nem confere se o documento é mesmo um documento de identidade; só prova a máquina de estados, o lease e a falha fechada em volta dela. Como ela lê só os primeiros 64 KiB, uma assinatura EICAR colocada depois disso passa e o documento vira `verified`.
- Um objeto recusado cujo apagamento falhou fica no bucket. A falha vai para o log, mas nenhuma varredura volta para apagá-lo depois.
- O gatilho é polling. Uma notificação do bucket (evento de objeto criado do MinIO ou do S3) não foi ligada, e por isso o atraso até a verificação depende do intervalo do worker.
- Não há checksum de conteúdo. O serviço confere número e tamanho das partes e o tamanho do objeto, mas não um SHA-256 declarado pelo cliente, então uma parte corrompida no caminho com o tamanho certo passaria.
- Um multipart aberto para uma chave que nenhuma linha conhece não é limpo por ninguém. Pelo desenho isso não acontece, porque a linha é gravada antes, mas não existe varredura do bucket que provaria isso, já que o MinIO não lista multipart por prefixo parcial.
- Duas réplicas expirando a mesma linha ao mesmo tempo abortam o mesmo multipart duas vezes. O segundo aborto é ignorado, mas isso foi visto só no código, não em teste.
- Duas réplicas da API disputando a mesma fila ao mesmo tempo só foram provadas no nível do store, com workers simultâneos num processo só.
- Não há criptografia do lado do servidor com chave por tenant, nem retenção ou apagamento do documento por pedido do titular.
- Nada disso está ligado no Compose, na demo pública nem no Kubernetes, e não houve teste de volume nem de uploads grandes perto do limite de 10.000 partes do S3.
