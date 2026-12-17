# Código de comprovante da transferência

Com esta página você entende como cada transferência ganha um código público curto, como `TRF-8kQ2xzAb`, que o cliente lê pelo telefone, cola num chat de suporte ou digita sem errar, enquanto o id interno continua sendo um GUID. Você também vê por que o código não revela quantas transferências o tenant fez, por que não serve para adivinhar o comprovante de outra pessoa e o que ainda ficou sem prova.

Versão em inglês: [en/RECEIPT-CODES.md](en/RECEIPT-CODES.md).

## O problema

O id da transferência é um GUID de 36 caracteres, derivado do tenant, de quem chama e da `Idempotency-Key` (veja [MULTITENANCY.md](MULTITENANCY.md)). Ele é ótimo para máquina e péssimo para gente: ninguém dita um GUID para o atendente. A saída óbvia, um número sequencial por tenant, resolve o tamanho mas cria dois problemas novos. O número conta o volume do banco parceiro para qualquer cliente que compare dois comprovantes, e o vizinho do número é o comprovante de outra pessoa, então basta somar um para tentar a sorte.

Por isso o código precisa de três coisas ao mesmo tempo: ser curto, ser único dentro do tenant e não deixar inferir nem a sequência nem o código de outra transferência.

## Como o código nasce

O código sai de três passos, todos em `ReceiptCodes` (`src/Services/Transfers/Lab.Transfers.Host/ReceiptCodes.cs`):

1. Um contador por tenant entrega o próximo número, sem buraco e sem repetição, dentro da mesma transação que grava o comprovante.
2. O número passa por uma permutação de Feistel de 40 bits, com 4 rodadas de HMAC-SHA256 e uma chave própria do tenant. Como toda permutação é uma bijeção, dois números diferentes nunca viram o mesmo valor, e números vizinhos viram valores sem relação aparente.
3. O [Sqids](https://sqids.org) (pacote `Sqids` 3.2.1, versão fixada em `Directory.Packages.props`) escreve esse valor com um alfabeto de 62 letras e dígitos embaralhado pela mesma chave do tenant, com tamanho mínimo de 8. Na frente entra o prefixo `TRF-`.

A chave do tenant é um HMAC da chave do serviço com o nome do tenant. Assim o mesmo número de sequência dá códigos diferentes em tenants diferentes, e o código de um tenant não ajuda em nada a entender o de outro. A lista de bloqueio padrão do Sqids continua ligada, e ela existe para manter palavrões comuns fora dos códigos.

O código é gravado e nunca decodificado. A consulta procura o valor exato na tabela, e é por isso que a reversibilidade do Sqids não é usada nem precisa ser.

## O trade-off entre decodificar, colidir e tamanho

| Opção | Dá para decodificar? | Colide? | Tamanho |
|---|---|---|---|
| Contador puro (`TRF-1042`) | Sim, é o próprio número, e revela o volume | Nunca | Mínimo, cresce com o volume |
| Sqids sobre o contador, com alfabeto secreto | Por quem tem o alfabeto. Sem ele, o Sqids não promete sigilo, e uma amostra grande de códigos sequenciais ajuda a reconstruir o embaralhamento | Nunca | Curto, cresce com o volume |
| Hash com chave truncado (HMAC do id em 8 caracteres) | Não | Sim, pelo paradoxo do aniversário: com 47 bits, cerca de 0,2% de chance de alguma colisão a cada milhão de códigos no tenant, por isso exige checar e tentar de novo sempre | Fixo |
| O desenho daqui: contador, permutação com chave e Sqids | Só com a chave do serviço | Nunca com a mesma chave, porque a permutação é uma bijeção. Só depois de trocar a chave, e aí o índice único pega | Fixo em 8 caracteres até cerca de 1,1 trilhão de transferências por tenant |

A escolha fica com o melhor de cada linha: o contador garante unicidade sem depender de sorte, a permutação esconde a sequência e o Sqids entrega um texto curto, sem `+`, `/` nem `=`, que cabe numa URL. O preço é ter um segredo a mais para guardar e um contador por tenant, que é uma linha quente no Postgres.

## Onde o código fica e por que sai uma vez só

O comprovante mora na tabela `transfer_receipts` do banco de Transferências (`ReceiptStore`), ao lado do estado da saga:

- `transfer_id` é a chave primária, então cada transferência tem no máximo um código. Um retry de quem mandou a chave chega ao mesmo id, encontra a linha e devolve o mesmo código. Outro tenant ou outro cliente com a mesma chave chega a outro id, e por isso ganha um comprovante próprio.
- O contador fica em `receipt_counters`, uma linha por tenant, incrementada com `INSERT ... ON CONFLICT DO UPDATE ... RETURNING` dentro da transação do comprovante. Se a transação volta, o número volta junto, e a sequência fica sem buraco.
- Dois pedidos com a mesma chave ao mesmo tempo esperam um pelo outro na linha do contador. O segundo encontra a transferência já gravada (`ON CONFLICT (transfer_id) DO NOTHING`), desfaz a própria transação e lê o código do primeiro.
- Os índices únicos em `(tenant, code)` e `(tenant, sequence)` são a última palavra. Se um código já estiver ocupado, o que só acontece depois de trocar a chave, a transação volta a um savepoint e tenta o número seguinte, até 8 vezes.

O `POST /transfers` grava o código antes de iniciar a saga. Se o processo cair entre os dois, o retry com a mesma chave encontra o código e inicia a saga, então o cliente não perde o código. Um código que ficou sem saga não aparece na consulta, que exige a transferência.

## Consulta e quem enxerga

O código volta em `receiptCode` no `202` do `POST /transfers` e no `GET /transfers/{id}`. A consulta pública é `GET /receipts/{code}`, que devolve o id da transferência, o status, o valor, as contas e a hora em que o código foi emitido.

Só o cliente que iniciou a transferência, dentro do tenant dele, consegue ler o comprovante. Qualquer outra pessoa recebe `404 receipt.not_found`, a mesma resposta de um código que não existe, por isso a consulta não confirma nem que o código é válido. Um código malformado é recusado antes de ir ao banco, com o mesmo 404. O `GET /transfers/{id}` e o stream seguem a mesma regra de dono: outro cliente, mesmo no mesmo tenant, recebe `404 transfer.not_found`. Um serviço do tenant ainda lê a transferência, mas o `receiptCode` só aparece para o dono.

A consulta passa pelo mesmo limitador de todas as rotas, a janela deslizante por chamador (`RateLimit:Global`, 600 por minuto por padrão), e uma rajada recebe `429` com `Retry-After`. Somado ao espaço de códigos, isso deixa a tentativa às cegas sem chance prática.

## A chave

A chave vem de `Transfers:Receipts:CodeKey`, com pelo menos 32 bytes. Sem ela, é derivada de `Auth:SigningKey` com um rótulo fixo, então réplicas que dividem a chave de autenticação geram os mesmos códigos sem segredo novo. Sem nenhuma das duas, como num `dotnet run` sem chave nenhuma, a chave é aleatória e vive enquanto o processo vive. Os códigos já emitidos continuam valendo, porque estão gravados, e um código novo que bata com um antigo é trocado pelo índice único.

## No console

O comprovante da transferência mostra o código acima do identificador da operação, com um botão de copiar, em português e em inglês. O identificador da operação continua no mesmo lugar e com o mesmo `data-testid`, e o código aparece com `data-testid="receipt-code"` só quando o servidor o devolve.

### Um comprovante para guardar

Quando a transferência chega a um estado final, concluída, desfeita ou parada à espera de alguém, o comprovante ganha um código de barras e dois botões: "Copiar como texto" e "Imprimir ou salvar em PDF". Enquanto ela roda não aparece nenhum dos dois, porque ainda não existe um resultado para guardar.

O texto copiado é um comprovante de 46 colunas em fonte fixa, na língua de quem lê, feito para colar num chat ou num e-mail sem perder o alinhamento. Ele traz a situação, o valor, a data, a tarifa, a chegada, cada etapa com o resultado e a hora, o código do comprovante e o identificador da operação. As contas aparecem só mascaradas (`•••• 4242`), então o texto nunca leva o identificador completo de uma conta nem o nome de uma conta do razão. Quem monta o texto é `transferText`, em `clients/web/src/features/transfer/receipt.ts`, e uma linha que não cabe nas 46 colunas quebra em duas, com o valor alinhado à direita.

A impressão usa o próprio navegador, que já tem os dados na tela, por isso não existe PDF gerado no servidor. A folha A4 (`ReceiptSheet`) só entra na página entre os eventos `beforeprint` e `afterprint`, de modo que um leitor de tela nunca encontra uma segunda cópia do comprovante, e imprimir pelo menu do navegador ou com `Ctrl+P` passa pelo mesmo caminho do botão. Os ouvintes desses eventos entram num efeito de layout, no mesmo commit que põe o botão de imprimir na página. Um efeito passivo só rodaria um instante depois, e uma impressão começada nesse intervalo sairia sem a folha: os testes do console pegavam exatamente isso de vez em quando. A folha de estilo `clients/web/src/styles/print.css` é um arquivo, o que respeita o `style-src 'self'` do console, e na impressão ela esconde a barra lateral, a barra do topo, o aviso de offline, as notificações, o resto da tela e qualquer diálogo aberto. A folha sai sempre clara, mesmo com o console no tema escuro.

O código de barras nasce do código do comprovante, ou do identificador da operação quando uma transferência desfeita não tem código. A mesma entrada desenha sempre as mesmas barras, sem diferença entre maiúsculas e minúsculas, e é desenhado com retângulos SVG, sem nenhum atributo `style`. Ele serve para reconhecer o comprovante de relance e não é uma simbologia que um leitor de código de barras decodifique: quem precisa digitar usa o código impresso ao lado.

## Como está provado

- `tests/Unit/Lab.Transfers.Tests/ReceiptCodesTests.cs`: o mesmo tenant e o mesmo número dão sempre o mesmo código; 100 mil números de um tenant dão 100 mil códigos distintos; mil códigos consecutivos não saem em ordem, dividem menos de meio caractere de prefixo em média e nunca diferem só no último caractere; o mesmo número em dois tenants e com duas chaves dá códigos diferentes; código malformado é recusado; chave curta é recusada.
- `tests/Integration/Lab.Transfers.IntegrationTests/TransferReceiptTests.cs`, contra Postgres real: o retry com a mesma `Idempotency-Key` devolve o mesmo código e grava uma linha só; 60 transferências pedidas três vezes cada, com 12 pedidos em paralelo, terminam com 60 códigos distintos e a sequência de 1 a 60 sem buraco; um código já ocupado é pulado e o número seguinte é usado; o dono lê o comprovante, e outro cliente do mesmo tenant, o mesmo cliente em outro tenant, um código desconhecido, um código em minúsculas e um texto qualquer recebem 404; sem token, 401; a quarta consulta com limite de 3 recebe 429 com `Retry-After`.
- `tests/Integration/Lab.Transfers.IntegrationTests/TransferKeyScopeTests.cs`, contra Postgres real: a mesma `Idempotency-Key` enviada por outro tenant e por outro cliente do mesmo tenant gera uma transferência independente, com contas, valor e código próprios, e o retry de cada um devolve a sua.
- `clients/web/src/features/flows.test.tsx`: o código aparece no comprovante com o botão de copiar em português e em inglês, copiar grava o código na área de transferência, e sem código no servidor nada aparece.
- `clients/web/src/features/transfer/receipt.test.ts`: o texto copiado cabe em 46 colunas, sai idêntico ao esperado em português e na língua certa em inglês, nunca leva o identificador completo de uma conta nem o nome de uma conta do razão, e não carrega espaço inseparável; o código de barras é o mesmo para o mesmo código em maiúsculas ou minúsculas e muda quando o código muda.
- `clients/web/src/features/transfer/ReceiptPaper.test.tsx`: copiar grava o texto na área de transferência; o botão monta a folha antes de abrir a impressão e ela sai da página no `afterprint`; imprimir pelo menu também monta a folha, mesmo quando começa no mesmo instante em que o botão de imprimir chega à página; uma transferência em andamento não oferece nada para guardar.
- `clients/web/e2e/receipt-print.spec.ts`, no Chrome com a API simulada no navegador, no desktop e num celular de 390 px, com o axe nos temas claro e escuro (WCAG 2 e 2.1, A e AA) sem violação: o texto lido de volta da área de transferência, o botão de imprimir chamando `window.print`, e a impressão renderizada em PDF pelo próprio Chrome, que dispara o `beforeprint` sozinho, saindo em uma página A4 (595 por 842 pontos) só com a folha, para a transferência concluída e para a desfeita, mesmo com o registro da saga aberto num diálogo.
- Cada uma dessas regras foi conferida com uma mutação que quebra o código de propósito e é pega pelos testes: tirar o `@page` A4, deixar o resto da tela ou os diálogos na impressão, ignorar maiúsculas no código de barras, não quebrar linhas longas, copiar o identificador completo da conta, manter o espaço inseparável, montar a folha numa transferência em andamento, esquecer o `beforeprint`, ouvir o `beforeprint` num efeito passivo e montar a folha depois de abrir a impressão.

## O que ainda não está provado

- A permutação é uma Feistel de 4 rodadas sobre 40 bits, construída aqui, e não um algoritmo de criptografia com preservação de formato revisado, como o FF1 do NIST. Ela esconde a sequência de quem olha os códigos, mas não foi analisada contra quem junta muitos códigos de propósito.
- A linha do contador serializa a emissão dentro de cada tenant. A vazão disso não foi medida, nem sob o teste de carga das transferências.
- A troca de chave só foi provada pelo teste do código ocupado, num processo. Réplicas com chaves diferentes ao mesmo tempo não foram testadas.
- A impressão só foi vista no Chrome sem interface. Safari, Firefox, uma impressora de verdade e o diálogo de impressão de cada sistema não foram testados, e o extrato da conta ainda não tem folha própria.
- Na demo pública, o smoke confere que o código de uma transferência concluída leva a ela e que um código malformado responde 404. A vazão sob carga continua sem medida.
