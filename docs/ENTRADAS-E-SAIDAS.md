# Entradas e saídas, o gráfico do console

Versão em inglês: [en/CASHFLOW.md](en/CASHFLOW.md)

Esta página explica como o console monta o gráfico de entradas e saídas da conta: o que conta como entrada, como o saldo de abertura fica de fora, como o cartão concilia com o razão e o que já foi testado.

> **Em palavras simples**
>
> - A tela de detalhe da conta mostra por padrão um gráfico de duas linhas por semana: o que entrou e o que saiu.
> - "Entrada" é só dinheiro que veio de fora, e "saída" é só dinheiro que foi para fora. Mover dinheiro entre as suas próprias contas não conta.
> - O gráfico de degraus do saldo continua lá, na visão **Razão**, e é ele que prova que o saldo bate com os lançamentos.
> - Tudo é calculado no navegador a partir do extrato que a API já entrega, sem endpoint novo.

## Onde fica

`clients/web/src/features/account`:

| Arquivo | Papel |
|---|---|
| `cashflow.ts` | Função pura de agregação: semanas e meses no calendário local do navegador, regra do saldo de abertura, reconciliação e títulos de data e de semana. Só as últimas 13 semanas e 12 meses são montados. |
| `cashflowGeometry.ts` | Eixo com valores redondos, separação de marcadores que quase empatam e escolha dos rótulos do eixo X (`planAxis`). |
| `CashflowChart.tsx` | O gráfico SVG, com todas as semanas ou meses da janela, o teclado, a semântica de `slider` e a tabela oculta. |
| `CashflowCard.tsx` | O cartão: três números, seletor Semana e Mês ao lado do gráfico, texto de ajuda, reconciliação, marca "Atualizando" e aviso curto de lista de contas que falhou. |
| `InlineNotice.tsx` | O aviso curto dentro da página, com botão "Tentar novamente", usado no erro do extrato e no erro da lista de contas. |
| `AccountSkeleton.tsx` | O esqueleto da tela inteira, com a forma do saldo, do cartão e da lista. |
| `useToday.ts` | Devolve o começo do dia local e o troca à meia-noite (temporizador) e quando a aba volta a ficar visível, para a "semana em curso" e a janela serem recalculadas sem recarregar. |
| `useOwnAccounts.ts` | Lê `GET /accounts` para saber quais contas são do próprio cliente e expõe `ids`, `failed` e `retry`. |
| `src/ui/cashflow.css` | Estilos, com tokens claro e escuro. |

A visão padrão é Entradas e saídas, e o seletor **Fluxo | Razão** do título da seção troca para o gráfico de degraus do saldo (`balance-chart`), que mantém todo o comportamento anterior.

## A regra de contagem

Cada linha do extrato é classificada uma vez:

| Classe | Critério | Conta como |
|---|---|---|
| Interna | `counterpartyAccountId` é uma conta do próprio cliente (lista de `GET /accounts`) | nada |
| Desfeita | débito de transferência cuja referência tem um estorno `:refund` correspondente, mais o próprio estorno | nada |
| Valor zero | linha com valor 0, como a abertura da conta | nada |
| Abertura | o primeiro depósito comum depois da linha `account-opened` (ver abaixo) | nada, aparece na conciliação como "Saldo de abertura" |
| Entrada | qualquer outra linha com valor positivo | Entradas |
| Saída | qualquer outra linha com valor negativo | Saídas |

O texto de ajuda do cartão (`cash.help`) explica essa regra em português e em inglês, para que ninguém precise adivinhar.

### Saldo de abertura

Como a API não tem um campo que marque o depósito de abertura, a regra usa a posição. A abertura é o **primeiro lançamento com valor diferente de zero depois da linha `account-opened`**, desde que seja um depósito comum: valor positivo, sem contraparte e sem sufixo `:credit` ou `:refund`. O "depois" segue o campo `revision` dos lançamentos quando todos o têm, de modo que um extrato que chega em outra ordem no array dá a mesma resposta; sem revisão, vale a ordem recebida. Se o primeiro movimento é uma compra ou um crédito de transferência, nenhum depósito vira abertura, e se o extrato não traz a linha de abertura, nada é adivinhado.

Com isso, o número bate com o desenho de referência aprovado (Bruno: Entradas 9.534,35 e líquido +1.157,52, sem os 1.640,00 do depósito de abertura), e o texto de ajuda e o bloco "Como a conta fecha" deixam isso claro. Uma conta que só recebeu o depósito de abertura mostra o estado vazio, com uma frase que explica por quê.

O limite conhecido é a conta nova cujo primeiro depósito é, na verdade, receita (o primeiro salário, por exemplo): esse valor é tratado como saldo inicial, e sem um campo na API não há como distinguir os dois casos.

## Reconciliação

Os valores são inteiros em centavos, nunca `float`, e por construção vale:

```
entradas - saídas + internas + desfeitas + abertura = soma de todas as linhas
```

A única checagem de verdade, portanto, é comparar a soma de todas as linhas com o saldo do razão. O cartão mostra o resultado dentro de um bloco recolhido (`cashflow-rec`), com a mensagem "Confere com o saldo da conta" ou "Ainda não confere" (`cashflow-rec-state`). O bloco diz que cobre **todo o histórico** da conta, com as datas da primeira e da última linha, enquanto os três números do cartão cobrem só a janela do gráfico. Uma linha com data inválida entra nessa soma mas não cai em nenhuma semana ou mês, e o bloco avisa quantas são. Aberto, o bloco começa com uma frase (`cashflow-rec-lead`) que diz de onde o resultado vem: a soma é refeita no navegador a partir das linhas do extrato e comparada com o saldo que a conta informa.

Enquanto `GET /accounts` não responde, o cartão mostra a marca "Atualizando" (`cashflow-updating`), porque nesse intervalo uma transferência entre contas próprias ainda seria contada como entrada ou saída. Os números e o gráfico **não são esmaecidos**, porque o esmaecimento levava os valores abaixo do contraste que a norma pede (2,3 para 1 no claro); o sinal é a marca, junto de uma nota para leitor de tela. Essa nota vai para uma região de status (`cashflow-updating-live`) que está sempre na página e só recebe o texto depois de montada, que é o que o leitor de tela precisa para falar. O cartão não usa `aria-busy`.

Se a lista falhar, os números ficam e aparece dentro do cartão um aviso curto (`cashflow-own-failed`) explicando isso, com "Tentar novamente". O aviso tem `role="alert"`, como os avisos do extrato, porque muda a forma de ler os números, e um status inserido já preenchido muitas vezes não é falado.

## Quando uma leitura falha

- **Extrato com erro, razão com 200** (`statement` em `useAccount` vale `loading`, `ready` ou `failed`): a página continua de pé, com o saldo, o cabeçalho e o botão Transferir, e no lugar do cartão aparece um erro do extrato (`statement-failed`, `role="alert"`) com "Tentar novamente", que repete só o extrato, nunca o razão. O selo do topo diz "Extrato indisponível" em vez de "Sincronizando", e o vazio "Nenhuma entrada ou saída ainda" só aparece quando o extrato carregou de verdade e não tem lançamento nenhum.
- **Extrato que falha numa releitura**: os últimos dados ficam na tela, com um aviso curto (`statement-stale`) e o mesmo botão, e o selo também diz "Extrato indisponível".
- **Razão com erro**: continua o cartão de tela cheia com "Tentar novamente", porque sem o saldo não há o que mostrar.
- **Carregando**: um esqueleto com a forma real da tela (saldo, título e seletores, os três números, a área do gráfico), sem salto quando os dados chegam, com o brilho desligado por `prefers-reduced-motion`.
- **Conta sem nenhum evento**: aparece uma mensagem só, no cartão do fluxo, com o botão "Fazer um depósito", e a aba de movimentações só surge quando há o que listar.

## Janela e semanas

- A semana é a ISO, no calendário local do navegador, de segunda a domingo. As chaves e os rótulos usam ano, mês e dia locais, e as semanas avançam pelo calendário (não somando 7 x 24 h), por isso o horário de verão não desloca nada. Um depósito no domingo às 23h em São Paulo fica na semana que acabou, e as datas batem com o extrato e a gaveta. São montadas até 13 semanas ou 12 meses, voltando a partir da última linha (ou de hoje, se for mais tarde), nunca da primeira linha para a frente. Uma linha com data anterior a 2000 ou mais de um dia depois de agora é tratada como sem data: entra na soma da conciliação, não cai em nenhuma semana e é avisada. Assim, um carimbo corrompido não trava a aba nem tira da janela a semana que está de fato em curso.
- A tela tem **uma só janela de tempo**. Os três números do cartão (Entradas, Saídas e Líquido) cobrem exatamente as semanas ou os meses desenhados, a linha "Totais de X a Y" diz o período e o Líquido informa em quantos dias foi apurado. A faixa de 30 dias que existia no cabeçalho foi retirada. A visão Razão tem a sua própria janela (7, 30 ou 90 dias) e conta todos os movimentos, por isso os números dela podem diferir, e o texto de ajuda avisa isso.
- **Todas as semanas aparecem, em qualquer largura**, sem paginação. Em celular cada coluna pode ter bem menos de 44 px (o teste exige pelo menos 24 px com 9 semanas e mais de 14 px com 13 semanas em 320 px), então, em vez de fingir uma coluna de 44 px, o toque cai na semana mais próxima do ponteiro, e os botões anterior e próximo têm 44 px. O eixo X nunca quebra linha: o dia vem sem o mês, e o mês aparece numa segunda linha só quando muda. O primeiro e o último rótulo sempre ficam; se não couberem todos, os do meio saem em passo regular contado a partir da última semana (os dados nunca saem), e a semana selecionada é sempre desenhada. Quando o rótulo parcial do começo ou do fim não tem espaço para o asterisco, o asterisco sai e o triângulo vazado continua marcando a semana parcial. O `*` fica à direita do número sem empurrá-lo.
- A semana em curso, ou a primeira quando começa antes do primeiro lançamento, é **parcial** e ganha triângulo vazado e asterisco. O pontilhado é mais estreito, ou seja, só o trecho que toca a semana ou o mês ainda em andamento é pontilhado. A primeira parcial fica com o trecho cheio e é marcada só pelo triângulo vazado e pelo asterisco, e no modo Mês os trechos entre meses completos ficam cheios. O título de uma semana em curso diz "até 12 dez", nunca um dia futuro, e um título que cruza o Ano Novo traz os dois anos.
- Ao abrir, a semana selecionada é a mais recente completa com movimento; se não houver, a mais recente com movimento; e se a conta não tiver movimento, aparece o estado vazio `cashflow-empty`. Se as semanas desenhadas não tiverem movimento mas o histórico tiver, aparece "Nenhuma entrada ou saída neste período" com o botão "Abrir o razão".
- **Três situações de resultado**: Sobrou (líquido acima de zero, triângulo cheio para cima), Faltou (abaixo de zero, triângulo para baixo) e Empatou (exatamente zero, inclusive semana sem movimento, marca neutra em forma de barra). A legenda tem as cinco chaves e o texto lido pelo leitor de tela diz a situação em minúsculas no meio da frase ("líquido R$ 0,00, empatou").
- As linhas são retas entre os pontos, para nenhuma curva inventar valor. Quando entradas e saídas quase empatam, os dois marcadores se afastam 12 px na vertical para os dois ficarem visíveis.
- O eixo Y usa valores redondos, e os marcos do eixo e os rótulos da faixa de Líquido também escrevem a moeda com o símbolo pequeno, elevado e com espaço (`CompactMoney`, mesma marcação do `Money`), em notação compacta com uma caixa de sufixo por idioma ("K" em inglês para qualquer moeda, "mil" em português). Os rótulos do Líquido que se tocariam saem no mesmo passo regular, mas o selecionado fica, e o valor exato está sempre no balão. O texto lido pelo leitor de tela, a tabela oculta e o valor do `aria-valuetext` são texto simples.

## Visão Razão

O gráfico de degraus do saldo manteve o comportamento anterior e ganhou algumas melhorias: eixo Y ajustado aos dados (o zero só aparece quando o saldo chega perto dele), balão posicionado fora da linha do cursor e, em celular, abaixo do gráfico em vez de por cima, e marcadores de aglomerado sem o número em celular. Aglomerados cujos centros ficariam mais perto que o vão são fundidos em um (um membro tardio de um aglomerado costumava ficar colado no começo do seguinte), e o eixo de datas tem sempre pelo menos três datas, mesmo em 320 px. Em celular o espaço sob o gráfico é reservado para o balão de propósito, para um toque nunca empurrar a página abaixo dele.

## Acessibilidade

- O gráfico é um `slider` focável (`aria-valuemin` 1, `aria-valuemax` o número de semanas, `aria-valuenow` a selecionada, `aria-valuetext` a frase com a semana, os valores e a situação). O slider faz o leitor de tela, em modo de navegação, deixar as setas para a página, o que um grupo comum não faz. As setas esquerda e direita (e cima e baixo) trocam a semana, e `Home` e `End` vão para a primeira e a última. O foco desenha um contorno fino em volta da área do gráfico, afastado dos rótulos do eixo, que ficam `aria-hidden`. Não existe mais uma região viva separada, por isso nada é falado duas vezes.
- Com mouse ou caneta, a escolha acontece ao pressionar. Com o dedo, ela acontece ao soltar, se não andou mais que 8 px, ou enquanto arrasta para o lado; um toque que vira rolagem vertical não muda nada.
- A tabela `cashflow-table` fica visualmente oculta e lista semana, entradas, saídas, líquido e situação.
- Cada semana tem uma coluna de clique invisível, mas nada depende só do ponteiro: os botões anterior e próximo têm 44 px e usam `aria-disabled` em vez de `disabled`, para o foco não se perder ao chegar na ponta. O resumo "Como a conta fecha" tem 44 px de altura em celular.
- Cor nunca é a única pista: linha cheia contra tracejada, círculo contra losango, texto nos chips de situação.
- O rótulo da semana selecionada no eixo X é sempre desenhado e em negrito.
- `prefers-reduced-motion` desliga as transições e o brilho do esqueleto.
- Cores forçadas: o botão apertado de Fluxo, Razão, Semana e Mês usa as cores de destaque do sistema, e o balão, os chips, os avisos e as divisórias ganham borda de verdade, porque as sombras que os desenhavam somem nesse modo.
- Os dois marcos `aside` (menu lateral e Nova operação) têm nome.
- Os valores usam sempre o componente `Money`: símbolo pequeno, elevado e com espaço, centavos em cinza e mínimo de 11 px. Em telas de 320 px, valores de seis e sete dígitos se reorganizam em linhas, sem cortar e sem rolagem horizontal.

## Como testar

```bash
cd clients/web
npx tsc -b
npx vitest run src/features/account
npx playwright test e2e/cashflow.spec.ts
```

O spec `e2e/cashflow.spec.ts` simula a rede com `page.route` (razão, extrato e `/accounts`), mas ainda cria um cliente pelo BFF, por isso precisa do stack no ar. Ele cobre teclado e o texto de valor do slider, foco nos botões de ponta, Semana e Mês, a visão Razão, símbolo da moeda, português e inglês, claro e escuro, vazio, valores de seis e sete dígitos em 320, 360 e 390 px, as nove semanas em celular sem paginação, 13 semanas em 390, 360 e 320 px, o toque que cai na semana mais próxima, o toque que começa uma rolagem vertical, o primeiro e o último rótulo do eixo em 390, 360 e 320 px nos dois idiomas, o símbolo nos rótulos do eixo, cores forçadas, o fuso America/Sao_Paulo, o empate, o trecho pontilhado do modo Mês, erro do extrato, erro da lista de contas, a marca "Atualizando" com `axe` nas quatro combinações de idioma e tema, esqueleto sem salto, aglomerados do razão que nunca se tocam, `axe` e contraste medido. Os testes de unidade rodam com `TZ=UTC` e trocam o fuso por teste. O spec também não depende do dia em que roda: o navegador fica com o relógio parado em 9 de dezembro de 2026, ao meio-dia UTC (`page.clock.setFixedTime`), no fuso UTC, e os lançamentos são montados a partir desse mesmo instante, por isso rótulos como "Oct 19 to 25" e a contagem de meses são fixos.

## O que não está provado

- Leitor de tela de verdade: o texto de valor do slider e a tabela foram verificados só no Chromium, por teste, e NVDA com Chrome e VoiceOver com Safari ainda precisam ser testados para confirmar que as setas chegam ao gráfico e que as regiões de status são faladas.
- Aba aberta por dias: a virada do dia está coberta por teste de unidade com relógio falso, não esperando a meia-noite.
- Toque em aparelho real: em celular as colunas são mais estreitas que 44 px de propósito, e a escolha da semana mais próxima do ponteiro foi medida no Chromium emulado, não com um dedo. Por isso os botões anterior e próximo, de 44 px, são o caminho garantido.
- Dados reais do stack local: o tenant local aceita só BRL e não tem usuários de demonstração, então as capturas usam extratos reais da demo pública, servidos por mock de rede.
