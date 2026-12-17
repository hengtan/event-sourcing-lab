# Extrato em duas versões: a do cliente e a técnica

Versão em inglês: [en/STATEMENT-TWO-VERSIONS.md](en/STATEMENT-TWO-VERSIONS.md)

Aqui você vê como a aba Extrato da tela de conta mostra o mesmo histórico para dois leitores: o cliente, que quer saber quanto entrou, quanto saiu e com quanto ficou, e quem audita o sistema, que quer ver cada versão do fluxo ao lado do lançamento contábil que ela gerou. A página explica de onde cada versão lê, por que a do cliente nunca recebe nada interno como as duas dizem quando uma projeção ainda não alcançou o fluxo e como a técnica separa esse atraso de um buraco de verdade.

## Onde fica

A tela de conta ganhou a aba **Extrato**, entre **Movimentações** e **Detalhes**. Quem não tem os detalhes de engenharia ligados (o interruptor da barra lateral) nem papel de operador ou administrador vê só a versão do cliente, sem seletor. Com os detalhes ligados, um seletor **Cliente / Técnica** aparece na barra das abas, e a tela abre na técnica.

| Arquivo | O que faz |
|---|---|
| `clients/web/src/features/account/statementVersions.ts` | Monta as duas versões a partir dos dados, sem React: `customerStatement` e `technicalStatement` |
| `clients/web/src/features/account/AccountStatement.tsx` | Desenha as duas versões |
| `clients/web/src/features/account/AccountScreen.tsx` | Põe a aba, o seletor e decide quando o diário é lido |
| `clients/web/src/features/account/journal.ts` | As regras de conferência que as duas telas técnicas usam, e `useJournal`, que agora pode ser lido de novo |

## A versão do cliente

Ela lê só as linhas do extrato (`GET /accounts/{id}/statement`), a mesma projeção da aba Movimentações. Mostra o período, as entradas, as saídas e o saldo final de todo o histórico, e depois as movimentações da mais antiga para a mais recente, cada uma com o saldo depois dela, como num extrato de banco impresso. A linha de abertura, que não move dinheiro, fica de fora, e o nome de cada movimentação sai de `describeKind`, a mesma função a que o `describeLine` da lista delega (estabelecimento, conta de destino mascarada ou o tipo em palavras). Ela recebe só o tipo, o estabelecimento e a conta já mascarada, porque é só isso que um `CustomerLine` guarda.

O que ela nunca desenha: tipo de evento, referência, versão do fluxo, id de correlação, código ou nome de conta contábil e id de conta completo. Esconder isso com CSS não basta, porque o texto copiado, lido por um leitor de tela ou impresso ainda levaria tudo junto. Por isso cada linha é projetada antes do desenho para um `CustomerLine`, que guarda só a posição, o tipo em palavras do cliente, o valor, a data, o estabelecimento e a outra conta já mascarada. O componente que desenha a versão do cliente recebe só esse resultado, então tipo de evento, referência, versão, correlação e id completo nem chegam a ele, nem em memória. Um teste confere o formato exato dessas linhas e que nenhum valor interno aparece no resultado serializado, e outro confere que nenhum deles chega ao DOM. O componente de fora, `AccountStatement`, ainda recebe as linhas inteiras e o diário, porque é ele quem monta as duas versões.

As somas correm em décimos de milésimo da unidade, o mesmo passo da conferência do diário, então uma história longa de centavos não acumula erro de ponto flutuante.

## A versão técnica

Ela junta cada linha do extrato com o lançamento do diário (`GET /accounts/{id}/journal`) que tem o mesmo id estável e desenha um bloco por versão do fluxo: a versão (`v03`), o tipo de evento, a hora, o valor, as partidas com débito ou crédito, código e nome da conta contábil, a linha "débitos menos créditos", o selo **Fecha** ou **Não confere** com o problema nomeado e o id de correlação. Acima dos blocos ficam a versão do fluxo, quantas linhas o extrato tem, quantos lançamentos o diário tem, o total de débitos, o total de créditos e a linha "N de M lançamentos fecham".

A conferência é a mesma da gaveta de cada lançamento (`checkJournal`): pelo menos duas partidas, cada partida com exatamente um lado positivo, débitos iguais a créditos e as partidas desta conta somando o valor da linha. Ou seja, a tela técnica não inventa uma regra nova, ela aplica a regra que já existe ao extrato inteiro.

O diário só é lido quando a versão técnica está na tela (ou quando a gaveta e a aba Detalhes já pediam). Um cliente comum nunca dispara essa leitura.

## Honestidade sobre o atraso das projeções

O extrato e o diário são duas projeções do mesmo fluxo de eventos, e qualquer uma pode ficar um instante atrás dele. O console já mostrava isso no topo ("Sincronizando") comparando `lines.length - 1` com a `version` do ledger. As duas versões do extrato levam essa comparação até o detalhe:

- **Cliente**: quando o fluxo tem versões acima da maior versão que o extrato tem, aparece "Mais N movimentações ainda estão chegando a este extrato. O saldo no topo já conta com elas." O saldo final do extrato continua sendo a soma das linhas que ele tem, sem completar com o saldo do topo, porque inventar uma linha que não chegou seria pior que dizer que ela está a caminho.
- **Técnica**: cada bloco diz qual lado falta, e se essa falta pode ser atraso. As duas projeções aplicam os eventos da categoria um de cada vez, na ordem da posição (`ProjectionHost` assina a categoria e chama `ApplyAsync` evento a evento, e `JournalProjection` grava ou só avança o checkpoint). Então um lado que já tem uma versão desta conta já passou por todas as anteriores, e só pode estar atrasado acima da maior versão que tem:
  - uma linha que move dinheiro, sem lançamento, com versão acima do maior lançamento do diário fica como **Ainda fora do diário**;
  - um lançamento sem linha, com versão acima da maior linha do extrato, fica como **Ainda fora do extrato** e é conferido só pelas próprias partidas;
  - a mesma falta abaixo dessa marca é uma lacuna: o bloco ganha o selo **Não confere** com uma nota dizendo que o lançamento (ou a linha) se perdeu ou foi sobrescrito, e um aviso de erro no topo conta as lacunas. Uma linha que falta no meio do extrato deixa o lançamento sem a linha com que seria comparado, e é por isso que ele não pode passar como conferido;
  - uma linha que não move dinheiro, como a abertura, fica como **Sem partidas**.

  Só o atraso de verdade fica fora do "Não confere". Quando o diário está atrás, o botão **Ler o diário de novo** relê o endpoint sem recarregar a tela, e fica ocupado (desabilitado, com `aria-busy`) até a resposta chegar. A contagem de "versões atrás do fluxo" também parte da maior versão que o extrato tem, e não do número de linhas, para que uma linha perdida no meio não apareça como atraso.

## Linhas gravadas antes de guardarem a versão do fluxo

As linhas do extrato só passaram a guardar a versão do fluxo de onde vieram a partir do commit que tornou o extrato rastreável. Uma linha gravada antes disso continua no read model, porque o deploy não reconstrói projeções, e a API devolve para ela o id `{conta}:legacy-{posição}`, enquanto o lançamento do diário sempre teve o id `{conta}:{versão}`. Ou seja, o id de uma linha antiga nunca aponta para o seu lançamento.

A versão técnica não adivinha o par pela posição. A posição de uma linha só é igual à versão do fluxo quando nenhum evento da conta deixou de gerar linha, e `HotAccountEnabled` já quebra essa igualdade. Ligar uma linha ao lançamento errado e conferir um contra o outro seria pior que admitir que o par não existe aqui. Por isso:

- uma linha antiga que move dinheiro e não tem lançamento com o mesmo id fica como **Sem par**, com selo neutro, o rótulo de versão `v–` e uma nota explicando por quê;
- um lançamento sem linha, abaixo da primeira linha que guarda a versão (ou de qualquer versão, quando nenhuma guarda), fica como **Sem par** enquanto houver linhas antigas, porque a linha dele pode ser uma delas, e é conferido só pelas próprias partidas;
- nenhum dos dois conta como lacuna, e um aviso informativo no topo diz quantas linhas antigas ficaram sem par.

As linhas antigas formam um prefixo do extrato, já que a projeção só acrescenta linhas e toda linha gravada depois guarda a versão. Então uma lacuna acima da primeira linha com versão continua sendo detectada numa conta que começou antes da mudança. A contagem de atraso do extrato ainda usa a posição de uma linha antiga como a versão dela, a mesma suposição que o selo "Sincronizando" já fazia.

A linha "N de M lançamentos fecham" conta só se cada lançamento fecha nas próprias partidas e, quando tem linha, contra ela. Uma lacuna não entra nessa conta, porque um lançamento sem linha pode fechar perfeitamente e uma linha sem lançamento não tem o que somar; ela aparece no aviso de erro logo acima e no selo do bloco.

Se o diário não puder ser lido, a versão técnica diz isso e oferece a mesma releitura, em vez de mostrar um extrato vazio que pareceria correto.

O diário pertence a uma conta. Quando a tela passa para outra conta, o `useJournal` descarta os lançamentos que leu para a anterior antes que a próxima leitura responda, de modo que o novo extrato nunca é cruzado com os lançamentos de outra conta. Sem isso, uma leitura que falhava na segunda conta deixava na tela os lançamentos da primeira: os blocos mostravam lacunas falsas e o aviso de que o diário não pôde ser lido nunca aparecia.

## Como foi provado

- `statementVersions.test.ts`: a ordem e o saldo depois de cada movimentação, os totais, a soma sem deriva de ponto flutuante, a contagem do que falta no extrato, a junção por id, a linha projetada para o cliente sem nada interno, o atraso de cada lado acima da maior versão do outro, um buraco no meio do diário e um no meio do extrato tratados como lacuna, os problemas `difference` e `line`, uma conta só com linhas antigas sem nenhuma lacuna e uma conta que começa com linhas antigas em que a lacuna acima da primeira linha com versão continua aparecendo.
- `journal.test.ts`: `useJournal` fica ocupado na releitura até o diário responder.
- `AccountStatement.test.tsx`: a versão do cliente não contém tipo de evento, referência, correlação, conta contábil nem versão; o aviso de atraso; os blocos, o selo, os totais e a contagem da técnica; o problema nomeado num lançamento desbalanceado; a lacuna no diário e no extrato com o selo "Não confere" e o aviso de erro; o botão de releitura e o estado ocupado dele; as linhas antigas como **Sem par**, sem "Não confere" e sem aviso de lacuna; a falha do diário; e, na tela inteira, que um cliente não vê o seletor e não lê o diário, enquanto com os detalhes ligados a tela abre na técnica e troca para a do cliente; e que, ao passar para outra conta cujo diário não pode ser lido, a tela mostra essa falha, sem nenhum bloco nem contagem da conta que deixou.
- As regras novas passaram por mutação: devolver a referência e o tipo de evento na versão do cliente, zerar a contagem de atraso, tratar uma linha sem lançamento como "sem partidas", somar em ponto flutuante, abrir a técnica sem os detalhes ligados e esconder os lançamentos que o extrato ainda não mostrou. Na correção das lacunas, mais sete: tratar a lacuna do diário como atraso, tratar a lacuna do extrato como atraso, devolver a linha inteira na versão do cliente, contar o atraso do extrato técnico pelo número de linhas, contar o atraso do cliente pelo número de linhas, dar à lacuna o selo de atraso e esconder o aviso de lacunas. Na correção das linhas antigas, mais seis: marcar a linha antiga como lacuna do diário, marcar o lançamento abaixo dela como lacuna do extrato, nunca dizer que a releitura está ocupada, esconder o aviso de linhas sem par, tirar o estado ocupado do botão e mostrar a posição de uma linha antiga como se fosse a versão. A correção da troca de conta acrescentou mais uma: manter os lançamentos da conta anterior quando a tela muda. Cada mutação foi pega por pelo menos um teste, e o código voltou ao original depois.
- `e2e/statement-versions.spec.ts` roda em Chrome com a API simulada no navegador, no desktop e num celular de 390 px: a versão do cliente sem nada interno e sem leitura do diário, o aviso quando o ledger está uma versão à frente do extrato, a técnica com sete lançamentos que fecham e a troca para a do cliente, um lançamento que falta no meio do diário mostrado como "Não confere" e não como atraso, e uma conta com linhas antigas toda **Sem par** e sem nenhum "Não confere", com o axe nos temas claro e escuro (WCAG 2 e 2.1, A e AA) sem violação e sem rolagem lateral.

## O que não está provado

- As duas versões contra os serviços de verdade, com uma projeção realmente atrasada. O atraso foi simulado no navegador.
- Uma lacuna produzida de verdade num banco. Ela foi simulada tirando um lançamento da resposta do diário; a regra se apoia na ordem de aplicação das projeções, lida no código, e não num teste de integração que apague um documento.
- Uma conta com linhas antigas num banco de verdade. O formato do id (`{conta}:legacy-{posição}`) foi lido em `AccountEndpoints.cs` e reproduzido na API simulada; nenhum teste roda contra o read model que já existe na VPS.
- O par de uma linha antiga com o seu lançamento. A tela não tenta, de propósito, então essas movimentações não são comparadas com o diário.
- Uma conta com contas quentes ligadas: `HotAccountEnabled` avança a versão do fluxo sem gerar linha, então o aviso de atraso das duas versões conta essa versão como pendente. É o mesmo comportamento do selo "Sincronizando" que já existia, e nenhuma configuração do deploy liga contas quentes.
- Um histórico longo. A tela mostra todo o histórico da conta sem paginação, como a aba Movimentações, e o endpoint do diário também não pagina.
- Impressão e cópia como texto, que ficam para outro item. Como a versão do cliente não renderiza nada interno, o que for impresso dela também não terá.
- Leitor de tela de verdade.
