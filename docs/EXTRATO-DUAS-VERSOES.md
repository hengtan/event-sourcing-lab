# Extrato em duas versões: a do cliente e a técnica

Versão em inglês: [en/STATEMENT-TWO-VERSIONS.md](en/STATEMENT-TWO-VERSIONS.md)

Aqui você vê como a aba Extrato da tela de conta mostra o mesmo histórico para dois leitores: o cliente, que quer saber quanto entrou, quanto saiu e com quanto ficou, e quem audita o sistema, que quer ver cada versão do fluxo ao lado do lançamento contábil que ela gerou. A página explica de onde cada versão lê, por que a do cliente nunca recebe nada interno e como as duas dizem quando uma projeção ainda não alcançou o fluxo.

## Onde fica

A tela de conta ganhou a aba **Extrato**, entre **Movimentações** e **Detalhes**. Quem não tem os detalhes de engenharia ligados (o interruptor da barra lateral) nem papel de operador ou administrador vê só a versão do cliente, sem seletor. Com os detalhes ligados, um seletor **Cliente / Técnica** aparece na barra das abas, e a tela abre na técnica.

| Arquivo | O que faz |
|---|---|
| `clients/web/src/features/account/statementVersions.ts` | Monta as duas versões a partir dos dados, sem React: `customerStatement` e `technicalStatement` |
| `clients/web/src/features/account/AccountStatement.tsx` | Desenha as duas versões |
| `clients/web/src/features/account/AccountScreen.tsx` | Põe a aba, o seletor e decide quando o diário é lido |
| `clients/web/src/features/account/journal.ts` | As regras de conferência que as duas telas técnicas usam, e `useJournal`, que agora pode ser lido de novo |

## A versão do cliente

Ela lê só as linhas do extrato (`GET /accounts/{id}/statement`), a mesma projeção da aba Movimentações. Mostra o período, as entradas, as saídas e o saldo final de todo o histórico, e depois as movimentações da mais antiga para a mais recente, cada uma com o saldo depois dela, como num extrato de banco impresso. A linha de abertura, que não move dinheiro, fica de fora, e o nome de cada movimentação vem do mesmo `describeLine` da lista (estabelecimento, conta de destino mascarada ou o tipo em palavras).

O que ela nunca desenha: tipo de evento, referência, versão do fluxo, id de correlação, código ou nome de conta contábil e id de conta completo. Esconder isso com CSS não basta, porque o texto copiado, lido por um leitor de tela ou impresso ainda levaria tudo junto. Por isso o componente simplesmente não recebe nem renderiza esses campos, e um teste confere que nenhum deles aparece no DOM.

As somas correm em décimos de milésimo da unidade, o mesmo passo da conferência do diário, então uma história longa de centavos não acumula erro de ponto flutuante.

## A versão técnica

Ela junta cada linha do extrato com o lançamento do diário (`GET /accounts/{id}/journal`) que tem o mesmo id estável e desenha um bloco por versão do fluxo: a versão (`v03`), o tipo de evento, a hora, o valor, as partidas com débito ou crédito, código e nome da conta contábil, a linha "débitos menos créditos", o selo **Fecha** ou **Não confere** com o problema nomeado e o id de correlação. Acima dos blocos ficam a versão do fluxo, quantas linhas o extrato tem, quantos lançamentos o diário tem, o total de débitos, o total de créditos e a linha "N de M lançamentos fecham".

A conferência é a mesma da gaveta de cada lançamento (`checkJournal`): pelo menos duas partidas, cada partida com exatamente um lado positivo, débitos iguais a créditos e as partidas desta conta somando o valor da linha. Ou seja, a tela técnica não inventa uma regra nova, ela aplica a regra que já existe ao extrato inteiro.

O diário só é lido quando a versão técnica está na tela (ou quando a gaveta e a aba Detalhes já pediam). Um cliente comum nunca dispara essa leitura.

## Honestidade sobre o atraso das projeções

O extrato e o diário são duas projeções do mesmo fluxo de eventos, e qualquer uma pode ficar um instante atrás dele. O console já mostrava isso no topo ("Sincronizando") comparando `lines.length - 1` com a `version` do ledger. As duas versões do extrato levam essa comparação até o detalhe:

- **Cliente**: quando o fluxo tem eventos que o extrato ainda não mostrou, aparece "Mais N movimentações ainda estão chegando a este extrato. O saldo no topo já conta com elas." O saldo final do extrato continua sendo a soma das linhas que ele tem, sem completar com o saldo do topo, porque inventar uma linha que não chegou seria pior que dizer que ela está a caminho.
- **Técnica**: cada bloco diz qual lado falta. Uma linha que move dinheiro e ainda não tem lançamento fica como **Ainda fora do diário**; um lançamento que o extrato ainda não mostrou fica como **Ainda fora do extrato** e é conferido só pelas próprias partidas; uma linha que não move dinheiro, como a abertura, fica como **Sem partidas**. Nenhum desses casos vira "Não confere", porque atraso não é erro. Quando o diário está atrás, o botão **Ler o diário de novo** relê o endpoint sem recarregar a tela.

Se o diário não puder ser lido, a versão técnica diz isso e oferece a mesma releitura, em vez de mostrar um extrato vazio que pareceria correto.

## Como foi provado

- `statementVersions.test.ts`: a ordem e o saldo depois de cada movimentação, os totais, a soma sem deriva de ponto flutuante, a contagem do que falta no extrato, a junção por id, os três estados de atraso e os problemas `difference` e `line`.
- `AccountStatement.test.tsx`: a versão do cliente não contém tipo de evento, referência, correlação, conta contábil nem versão; o aviso de atraso; os blocos, o selo, os totais e a contagem da técnica; o problema nomeado num lançamento desbalanceado; o botão de releitura; a falha do diário; e, na tela inteira, que um cliente não vê o seletor e não lê o diário, enquanto com os detalhes ligados a tela abre na técnica e troca para a do cliente.
- As regras novas passaram por mutação: devolver a referência e o tipo de evento na versão do cliente, zerar a contagem de atraso, tratar uma linha sem lançamento como "sem partidas", somar em ponto flutuante, abrir a técnica sem os detalhes ligados e esconder os lançamentos que o extrato ainda não mostrou. Cada mutação foi pega por pelo menos um teste, e o código voltou ao original depois.
- `e2e/statement-versions.spec.ts` roda em Chrome com a API simulada no navegador, no desktop e num celular de 390 px: a versão do cliente sem nada interno e sem leitura do diário, o aviso quando o ledger está uma versão à frente do extrato, a técnica com sete lançamentos que fecham e a troca para a do cliente, com o axe nos temas claro e escuro (WCAG 2 e 2.1, A e AA) sem violação e sem rolagem lateral.

## O que não está provado

- As duas versões contra os serviços de verdade, com uma projeção realmente atrasada. O atraso foi simulado no navegador.
- Um histórico longo. A tela mostra todo o histórico da conta sem paginação, como a aba Movimentações, e o endpoint do diário também não pagina.
- Impressão e cópia como texto, que ficam para outro item. Como a versão do cliente não renderiza nada interno, o que for impresso dela também não terá.
- Leitor de tela de verdade.
