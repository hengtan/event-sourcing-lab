<img src="../assets/icons/timetravel.svg" width="56" align="right" alt="">

# Front: o console do lab

Aqui você encontra como o console do lab foi pensado: os princípios, as telas, o sistema visual e o que cada fase provou. O front não é um app de banco, e sim um instrumento de ensino, que mostra o que num sistema assíncrono costuma ficar invisível: o evento, a consistência eventual, a saga e a coreografia. Por isso cada tela existe para responder uma pergunta que o backend sozinho não responde.

Antes de ler o resto, abra o [protótipo](prototype/index.html) no navegador. Ele é estático, usa dados de uma execução real e tem três telas, que você abre direto por estes links: `#conta`, `#transferencia`, `#transferencia/bad`, `#pedido`, `#pedido/no`.

## Princípios

Os princípios vêm do [guia de design](DESIGN.md) e aqui são aplicados à interface.

1. **Mostrar o invisível**: toda tela tem uma camada que revela o que aconteceu: versão do stream, evento, passo da saga, serviço que reagiu.
2. **Consistência eventual é um estado, não um erro**: "aceito" e "refletido" são coisas diferentes, e a tela diz qual das duas vale. Por isso não existe spinner que bloqueia.
3. **Uma ação, um gesto**: o contexto já sabe a conta, então depositar é um toque, não um formulário, e o atalho `⌘K` leva a qualquer id ou ação.
4. **Movimento que explica**: um evento aterrissa na linha do tempo, um passo da saga se preenche, uma compensação anda para trás. Tudo leva entre 200 e 400 ms, sem enfeite, e desliga com `prefers-reduced-motion`.
5. **Restrição**: uma cor de destaque, um raio de borda (20) e uma família de tipo, com a hierarquia feita por tamanho e espaço, não por cor.
6. **Erro com palavra humana**: o código estável vem de `title`, e uma tabela única o traduz em frase.

## Quais telas cobrem as 22 operações

| Tela | Pergunta que responde | Operações |
|---|---|---|
| **Conta** | Quanto eu tenho e por quê? | `openAccount`, `getAccount`, `getLedger`, `deposit`, `withdraw`, `authorizeCardPurchase` |
| **Linha do tempo** | O que aconteceu, e como era antes? | `getStatement`, `getBalanceAt`, `getSpending` |
| **Transferência** | O que a saga fez, e desfez? | `startTransfer`, `getTransfer` |
| **Pedido** | Quem já reagiu? | `placeOrder`, `getOrder`, `getPayment`, `getFraudFlag`, `getInvoice`, `getNotifications` |
| **Estoque** | Quanto há de cada item? | `getStock`, `setStock` |
| **Privacidade** | O dado sumiu e o pedido ficou? | `erasePersonalData` |
| **Oficina** | A leitura é reconstruível? | `rebuildProjection` |
| *Interna, sem tela* | O passo que a saga chama | `transferOut` |

`transferOut` não ganha botão de propósito. Quem o chama é o orquestrador, e expô-lo ao usuário permitiria debitar sem passar pela saga, que é justamente o que ela existe para impedir.

## O que a API impõe à tela

Cada tipo de chamada se comporta de um jeito, verificado com os serviços rodando, e pede uma reação diferente da tela.

| Tipo | Resposta | O que a tela faz |
|---|---|---|
| **Escrita em conta** (`deposit`, `withdraw`, `authorizeCardPurchase`) | `200` já com `balance` e `version` novos | Atualiza o saldo com a própria resposta, sem esperar, porque a escrita é síncrona |
| **Leitura forte** (`getLedger`, `getBalanceAt`) | Vem do stream de eventos | Está sempre atual, por isso serve para confirmar |
| **Leitura de projeção** (`getAccount`, `getStatement`, `getSpending`) | Vem do Mongo, pode atrasar | Mostra "Sincronizando" quando atrasada |
| **Escrita assíncrona** (`placeOrder`, `startTransfer`) | `202` com um id | Consulta o recurso até um estado final |

Para saber se a projeção atrasou, compare o extrato com o `ledger`: o extrato tem uma linha por evento e o `ledger` traz a `version`. Se `lines.length - 1 < version`, a projeção ainda não chegou lá, e isso dispensa um endpoint novo.

A consulta para só num estado final. Na transferência, os finais são `Completed`, `Compensated` ou `NeedsAttention`, enquanto `Running` e `Compensating` são intermediários. No pedido, os finais são `Completed` ou `Cancelled` (com `reason`), e `Pending` e `Paid` são intermediários.

Como o pedido não tem endpoint agregado, a tela consulta cinco serviços em paralelo e monta a constelação. Um 404 em pagamento ou nota logo depois do `POST` quer dizer "ainda não", ou "nunca" num pedido cancelado por falta de estoque. Já o 404 de `/flags` é ambíguo, porque pode ser sem alerta ou ainda não analisado.

## Sistema visual

| Token | Claro | Escuro |
|---|---|---|
| Fundo | `#F5F5F7` | `#000000` |
| Superfície | `#FFFFFF` | `#1C1C1E` |
| Superfície 2 | `#F5F5F7` | `#2C2C2E` |
| Texto | `#1D1D1F` | `#F5F5F7` |
| Texto secundário | `#6E6E73` | `#A1A1A6` |
| Destaque (texto e foco) | `#0071E3` | `#2997FF` |
| Destaque (fundo do botão, texto branco) | `#0071E3` | `#0A67C9` |
| Perigo (fundo do botão, texto branco) | `#C4201B` | `#D70015` |
| Feito, desfeito, falhou (texto) | `#1B7F3A`, `#9A5B00`, `#C4201B` | `#30D158`, `#FF9F0A`, `#FF6961` |

O destaque claro é `#0071E3` e não o `#0A84FF` do guia, porque `#0A84FF` com texto branco não chega a 4,5:1. No tema escuro a mesma conta vale para o botão (`#0A84FF` com branco dá 3,65:1, e o vermelho do perigo dá 3,41:1), então o fundo do botão ganhou um token próprio mais escuro, separado da cor do texto, que no escuro ficou mais claro para passar em todos os fundos. Os tons de estado também têm uma variante escura para texto no tema claro: o laranja vivo sobre quase branco dá cerca de 2:1. O problema apareceu num screenshot do protótipo e foi corrigido lá.

- **Tipografia:** SF Pro, com Inter fora da Apple. O saldo usa 56 a 88 px, peso 600, espaçamento −0,04 em e números tabulares, e código e ids ficam em mono.
- **Forma:** raio 20 nos cartões, pílula nos botões, sombra de duas camadas bem suave, filete de 1 px em vez de borda grossa.
- **Vidro:** só na barra superior (desfoque 24 px, saturação 180%), porque em mais lugares vira enfeite.
- **Espaço:** escala de 4, com respiro generoso e conteúdo de no máximo 720 px.
- **Movimento:** curva `cubic-bezier(.2,.8,.2,1)`, 200 a 400 ms.

## Componentes

| Componente | O que faz |
|---|---|
| `BalanceHero` | Saldo grande, chip de versão, chip "Sincronizado" ou "Sincronizando" |
| `EventTimeline` | Eventos do extrato com o tipo, a hora e a referência. Os futuros ficam apagados ao viajar no tempo |
| `TimeTravelSlider` | Ao arrastar, chama `getBalanceAt`, anima o saldo e mostra `eventsApplied` |
| `SagaStepper` | Um cartão por passo, com a natureza (compensável, pivot, repetível) e o ponto sem volta tracejado, e a compensação anda para trás |
| `ServiceRing` | Os serviços num anel, sem nó central para não sugerir orquestração, e cada um acende quando responde |
| `CommandBar` | `⌘K`: colar um id abre a tela certa, digitar uma ação a executa |
| `HoldToConfirm` | Segurar para confirmar o `erasePersonalData`, que não tem volta |
| `PhaseChips` | Aceito, em andamento, refletido |

## Regras de integração

- **Uma `Idempotency-Key` por intenção, não por clique**: gere a chave ao abrir o formulário e reuse no retry. Repetir devolve a mesma resposta, e a tela mostra "Já recebemos este pedido" em tom calmo, sem erro.
- **Consulta com recuo:** 500 ms, depois 1 s, depois 2 s, parando nos estados finais. Ainda não há SSE.
- **Link para o trace**: o `X-Correlation-Id` de cada operação vira um botão que abre o Jaeger, ou seja, o "mostrar o invisível" levado até o fim.
- **A chave admin fica só em memória**: nunca vai para `localStorage` nem para log, e a Oficina pede a chave de novo a cada sessão.
- **Um único tradutor de erro**: o `errorCode()` do client alimenta uma tabela de códigos para frases, e o resto da interface nunca lê `detail`.

## O que a API não oferece, e o front precisa contornar

| Lacuna | Efeito na interface | Saída |
|---|---|---|
| Sem endpoints de listagem | Não existe "minhas contas" nem "meus pedidos" | Guardar os ids criados em `localStorage` por aparelho e entrar colando um id. Se virar requisito, é um endpoint a mais no backend |
| Sem autenticação | Não há login, e a conta é identificada por `holderId` digitado | Não fingir um login e deixar claro que é um laboratório |
| Sem push | A tela consulta | Recuo e parada nos finais, e SSE entra se a consulta incomodar |
| Sem endpoint agregado de pedido | Cinco consultas por pedido | Aceitável num lab; num sistema real, um BFF |
| 404 de `/flags` ambíguo | Não dá para dizer "analisado e limpo" de "ainda não" | Mostrar "sem alerta" e documentar |

## Plano

| Fase | Entrega | Prova |
|---|---|---|
| F0 | Protótipo estático e este documento | Está pronto |
| F1 | App React com Vite e TypeScript, os tokens e o client `@lab/api-client`, tela Conta ao vivo | Depositar atualiza o saldo e a linha do tempo contra os serviços reais. **Feita no código** (`clients/web`), ver abaixo o que foi provado |
| F2 | Transferência e Pedido ao vivo, `CommandBar` | A saga compensada aparece como no protótipo, só que com dado real. **Feita no código**, ver abaixo |
| F3 | Privacidade, Estoque, Oficina, link para o Jaeger | Apagar o dado pessoal mantém o pedido visível. **Feita no código**, ver abaixo |
| F4 | Acessibilidade e testes | Navegação por teclado completa, contraste AA e teste de ponta a ponta no CI. **Feita no código**, ver abaixo |

### F1: o que existe e o que foi provado

O app está em `clients/web`, e `make web` o sobe em `http://localhost:5173`, a origem que o CORS dos serviços aceita. A tela Conta mostra saldo, versão e o estado "Sincronizado" ou "Sincronizando", oferece depósito, saque e cartão, e traz a linha do tempo e a viagem no tempo por `getBalanceAt`. A chave de idempotência nasce por intenção e é reaproveitada no retry.

O que está provado: type-check, 21 testes contra um serviço simulado, 2 testes contra o Accounts real (`make web-test`, também no CI) e o build de produção (cerca de 75 KB comprimido).

Falta provar a tela rodando num navegador de ponta a ponta. A extensão do Chrome deixou de responder na tentativa, eu não insisti, e o que se viu foi só o carregamento da primeira tela, no tema escuro. Interação, tema claro, celular e leitor de tela continuam sem verificação.

O teste contra o serviço real pegou um erro: o serviço simulado usava nomes de evento e valores que o Accounts não devolve. Os tipos de linha reais são `account-opened`, `deposit`, `withdrawal`, `card-purchase` e `transfer-out`, e as saídas vêm com valor negativo. É por isso que o teste opt-in existe.

## F2: o que existe e o que foi provado

- **Transferência** (`#/transfers`, `#/transfers/<id>`): formulário com `Idempotency-Key` por pedido (a mesma chave é reaproveitada se o envio falhar e for repetido) e a tela da saga, que acompanha o estado com backoff até `Completed`, `Compensated` ou `NeedsAttention`. A linha do tempo mostra cada etapa como feita, falhou ou desfeita, e a razão técnica do servidor nunca aparece: vira uma frase em português.
- **Pedido** (`#/orders`, `#/orders/<id>`): formulário com reposição de estoque (só para a equipe, `operator` ou `admin`; um cliente recebe o aviso de que repor é tarefa da equipe) e a tela "Quem já reagiu", que lê pedido, pagamento, antifraude, nota fiscal e notificações a cada ciclo e para só quando o pedido está de fato fechado.
- **CommandBar** (`⌘K` ou `Ctrl+K`): cole um id e a tela descobre sozinha se é conta, transferência ou pedido, ou digite uma ação para ir até ela. `Esc` fecha.
- **Provado**: 39 testes com serviços simulados que usam os formatos reais capturados (histórico `passo:estado`, motivos `out_of_stock:<sku>`), e 6 testes `LAB_LIVE=1` contra os serviços de verdade: transferência concluída, transferência compensada com o saldo devolvido, pedido cancelado por falta de estoque e pedido concluído com pagamento, nota e aviso. Os testes "sem `wait`" reprovam se o valor padrão deixar de ser estável.
- **Não provado**: nenhum clique em navegador real. A extensão do Chrome não respondeu de forma estável, então a interação, o tema claro, o celular, o Safari e o leitor de tela continuam sem verificação.
- **Lacunas do contrato que a tela contorna**: `history` é uma lista de textos `passo:estado` (sem tipo), `404` em `/flags/{orderId}` não distingue "sem alerta" de "ainda não analisado", e não existe endpoint que reúna as reações de um pedido, então a tela faz cinco leituras por ciclo.

## F3: o que existe e o que foi provado

- **Estoque** (`#/stock`): consulta a quantidade de um SKU, que é o que decide se um pedido segue ou é cancelado. Definir essa quantidade é tarefa da equipe (`operator` ou `admin`), e um cliente que tenta recebe o aviso de que só a equipe pode repor.
- **Privacidade** (`#/privacy`): apaga os dados pessoais de um cliente, com confirmação em duas etapas porque a chave é descartada e não há volta. Depois do apagamento a tela relê o pedido e mostra que ele, o total e a nota continuam, enquanto o destinatário aparece como "Dado apagado".
- **Oficina** (`#/workshop`): pede a reconstrução de uma das três projeções. A chave de operador é digitada, vive só na memória da tela e é apagada depois de cada envio. A tela distingue chave errada (401) de serviço sem chave configurada (404 sem corpo).
- **Rastros**: o link do menu abre o Jaeger. O link por operação (conta, transferência, pedido) continua só na tela Conta, porque as outras telas abrem por id e não têm o `X-Correlation-Id` de quem iniciou.
- **Provado**: 49 testes com serviços simulados, e 9 testes `LAB_LIVE=1` contra os serviços de verdade, entre eles apagar o e-mail de um pedido real (o pedido, o total e a nota ficam e o destinatário vira `[erased]`) e reconstruir a projeção de saldo com o extrato idêntico antes e depois.
- **Não provado**: clique em navegador real, como na F2.

## F4: o que existe e o que foi provado

- **Teste de ponta a ponta** (`make web-e2e`, `npm run e2e` em `clients/web`): 10 cenários em Chrome de verdade, contra os serviços reais, que cobrem abrir conta, depositar, sacar, recusar saque sem saldo, transferência concluída, transferência compensada com o dinheiro de volta, pedido cancelado e depois concluído com todas as reações, barra de comandos pelo teclado, apagar dados pessoais e a checagem de acessibilidade. O teste também falha se o navegador bloquear qualquer requisição (por exemplo CORS) ou se a página lançar um erro não tratado.
- **Acessibilidade**: o axe-core roda em 8 telas e na barra de comandos, nos temas claro e escuro, com as regras WCAG 2 A e AA e WCAG 2.1 A e AA, e não acha violação, inclusive de contraste de texto. O contraste dos tokens foi calculado antes e corrigido onde falhava (ver o sistema visual).
- **Teclado**: o primeiro `Tab` cai em "Pular para o conteúdo", que leva o foco ao conteúdo. A cada navegação o foco vai para o título da tela e a aba ganha um título por tela. A barra de comandos prende o foco enquanto está aberta, `Esc` fecha e o foco volta para onde estava.
- **Bugs que só o navegador mostrou**: no modo de desenvolvimento o React roda os efeitos duas vezes, e isso mandava o foco para o título ao carregar, pulando o link de atalho; a barra de comandos também roubava o foco na montagem. Os testes de unidade não pegavam nenhum dos dois.
- **Não provado**: leitor de tela de verdade (VoiceOver, NVDA), Safari e Firefox, celular, e o uso de uma tela fora do Chrome. O axe pega uma parte dos problemas de acessibilidade, não todos.

## O que o protótipo não prova

- Ele é estático: não chama a API, e o movimento mostra a ideia, não o tempo real.
- Foi visto no tema escuro e, numa cópia sem o bloco escuro, no claro. Não foi testado em celular, em Safari nem com leitor de tela.
- A ordem em que os serviços acendem no anel é ilustrativa, já que a ordem real depende de quem processa primeiro.

## Extrato

O extrato segue extratos reais de banco (BB, Itaú, app móvel) e copia deles o saldo depois de cada lançamento, o agrupamento por dia com o saldo do dia, os totais de entradas e saídas e o filtro Tudo/Entradas/Saídas. Entrada aparece em verde com `+` e saída em vermelho com `−`, e o sinal e a seta existem para que a cor nunca seja o único sinal (WCAG 1.4.1). Na compra no cartão, o estabelecimento é o título da linha.

A aba Extrato mostra o mesmo histórico em duas versões. A do cliente lê só as linhas do extrato, em ordem cronológica, com período, entradas, saídas, saldo final e o saldo depois de cada movimentação, e nunca renderiza tipo de evento, referência, versão, correlação ou conta contábil. A técnica, que só aparece com os detalhes de engenharia ligados, põe cada versão do fluxo ao lado do lançamento do diário, com as partidas e a conferência. As duas dizem quando o extrato ou o diário ainda não alcançou o fluxo, sem tratar atraso como erro, e a técnica marca como **Não confere** a versão que falta num lado que já passou dela, porque isso é lacuna e não atraso. O desenho, as regras e o que foi provado estão em [EXTRATO-DUAS-VERSOES.md](EXTRATO-DUAS-VERSOES.md).

## Caminho de volta, conferência com nome e escolhas que mostram a consequência

Seis ajustes pequenos fecham lacunas que só aparecem para quem chega ao console sem conhecer o projeto: de onde a pessoa veio e como sai, o que cada painel técnico está mostrando e o que uma escolha vai causar antes de ser confirmada.

- **Caminho de volta**: a marca na barra lateral é um link para o início do console, e o rodapé da barra tem um botão "Sair" sempre visível, cujo nome acessível diz de quem é a sessão que termina (o item do menu do usuário continua lá). Quando o build recebe `VITE_LAB_DOCS_URL`, a barra lateral ganha o link "Documentação" e, na tela de entrada, a marca e o link "Voltar para a documentação" levam ao mesmo endereço. Sem a variável nenhum desses links existe, porque numa máquina local não há um site de documentação para onde voltar.
- **Entrada explicada no lugar**: o seletor de banco mostra a moeda de cada opção e uma frase que diz o que a escolha significa, já que cada banco é um tenant isolado com a própria moeda. Quando o build recebe `VITE_LAB_DEMO_GUIDE_URL`, a tela mostra um aviso de que o cadastro está fechado na demonstração e um link para a lista de usuários de demonstração. O aviso não traz a senha nem a lista, que continuam fora do bundle.
- **Registro da saga num diálogo**: com os detalhes técnicos ligados, o cartão de etapas da transferência tem um link que abre o registro que a saga gravou, na ordem, com o horário de cada linha quando a API informa, o id de correlação com botão de copiar e o link do trace. O nome é "registro da saga" de propósito, porque são as entradas do `history` da saga e não eventos do event store. Uma entrada que o console não conhece aparece crua, com o rótulo "Registro sem descrição", em vez de sumir, e ao fechar o diálogo o foco volta para o link que o abriu.
- **Conferência com problema nomeado**: a prova de um lançamento não diz mais só se fecha ou não. Ela passa por quatro regras, nesta ordem, e para na primeira que falha: o lançamento tem pelo menos duas partidas; cada partida tem exatamente um lado com valor positivo; débitos e créditos somam o mesmo; e as partidas desta conta somam o valor da linha do extrato (regra pulada quando nenhuma partida cita a conta). Cada lançamento recebe o selo "Fecha" ou "Não confere", com um ícone além da cor, e a frase do problema aparece junto. Na aba de detalhes, a linha "Conferência do razão" conta quantos lançamentos fecham e aponta a versão do fluxo do primeiro que não confere.
- **Uma frase de abertura em cada painel técnico**: o cartão de etapas, a prova do lançamento, a reconciliação do cartão de entradas e saídas e o registro da saga começam com uma frase que diz o que o painel mostra e de onde o dado vem.
- **Escolhas que mostram a consequência**: no formulário de transferência, o campo de valor mostra o saldo que sobra depois da transferência, quanto falta quando o valor passa do disponível e a hora em que o saldo foi lido quando a leitura tem mais de um minuto. O número é o mesmo da folha de revisão. O espaço de três linhas fica reservado desde que a conta de origem aparece, antes mesmo de o saldo chegar, por isso o botão de revisar não muda de lugar quando o saldo carrega, enquanto a pessoa digita nem quando a hora da leitura entra como terceira linha.

A comparação da conferência usa passos de 0,0001, que é a menor unidade de qualquer moeda aceita pela plataforma (a CLF tem quatro casas), e não centavos. Assim uma moeda de três casas, como BHD ou KWD, não dispara um alarme falso, e um resto menor que um centavo não passa escondido.

As três variáveis são lidas no build e passam por `safeLinkUrl`, que só aceita `http(s)` absoluto ou um caminho da mesma origem. Um valor inválido remove o link em vez de virar um endereço `javascript:` ou de outra origem disfarçada.

| Variável | O que liga | Valor na demo pública |
|---|---|---|
| `VITE_LAB_DOCS_URL` | link "Documentação" na barra lateral, marca e link de volta na tela de entrada | `/docs/` |
| `VITE_LAB_DEMO_GUIDE_URL` | aviso da demonstração na tela de entrada, com o link para a lista de usuários | a seção de cadastro em [docs/en/DEMO.md](en/DEMO.md) |
| `VITE_LAB_DEMO_GUIDE_URL_PT` | o mesmo link quando o console está em português (sem ela, vale o endereço geral) | a seção de cadastro em [docs/DEPLOY.md](DEPLOY.md) |

Quem define os três valores da demo é o `scripts/vps/build-console.sh`, que também falha se um dos dois endereços da lista, o geral ou o do console em português, não chegar ao bundle.

- **Provado**: testes de unidade para as regras da conferência, o resumo por conta, as linhas do registro da saga, a prévia do saldo, os links e o validador de endereço, e essas regras foram conferidas com mutações que quebram o código de propósito e são pegas por eles. A posição do botão de revisar é provada no navegador, com o saldo segurado até depois da primeira pintura e o relógio adiantado dois minutos para a terceira linha aparecer: com a altura reservada para duas linhas, ou sem a reserva antes de o saldo chegar, o teste reprova. O `e2e/way-back-and-proof.spec.ts` roda em Chrome com a API simulada no navegador, no desktop e num celular de 390 px, com o axe nos temas claro e escuro (WCAG 2 e 2.1, A e AA) sem violação. Um dos grupos sobe o próprio Vite com as três variáveis, para provar a tela de entrada e a barra lateral do build publicado.
- **Não provado**: a posição do botão quando uma linha da prévia quebra em duas por causa de um valor muito longo numa tela estreita, esses cenários contra os serviços de verdade, a demo pública depois de um deploy com as variáveis, o destino do link do trace e a leitura com leitor de tela.

## Regras de celular nas listas e tabelas

Num celular de 390 ou 360 px, nenhuma lista ou tabela do console esconde um dado nem obriga a rolar de lado. Antes desta mudança, a tela de analytics passava de 600 px de largura num aparelho de 360 px, a fila de operações passava 4 px, a lista de contas escondia a coluna de moeda abaixo de 900 px, o horário de uma compra sumia no fim da linha do extrato e a prova de um lançamento cortava o número da conta na partida do razão. As regras abaixo valem a partir de 640 px para baixo, por isso o desktop e o tablet não mudam.

- **Tabela que reempilha com rótulo**: o componente `Table` e a tabela semanal de analytics usam a classe `restack`. No celular, cada linha vira uma pequena grade: a primeira coluna abre a linha, a coluna de ações (cujo cabeçalho só existe para leitor de tela) fica ao lado dela, e cada outra célula mostra o próprio cabeçalho como rótulo, à esquerda do valor. O rótulo vem de `data-label` e é desenhado por CSS com texto alternativo vazio (`content: attr(data-label) / ""`), então o leitor de tela continua anunciando o cabeçalho da coluna uma vez só e o texto da célula não muda. Como trocar o `display` de uma tabela faz alguns navegadores perderem a semântica, as duas tabelas declaram `role` de tabela, grupo de linhas, linha, cabeçalho e célula.
- **Nenhum estado perdido**: a moeda da lista de contas deixou de ser `hideOnSmall` e aparece rotulada no celular. Só a tendência continua escondida em telas pequenas, porque é um desenho que repete o que o saldo já diz.
- **Linha que mantém o que importa**: no extrato, o título e a linha de detalhe quebram em vez de terminar em reticências, de modo que o horário e a referência continuam visíveis. Na prova técnica de um lançamento, o nome da conta do razão quebra e o final mascarado da conta (`•••• 4242`) não some.
- **Navegação que cabe no polegar**: os grupos de botões (`Segmented`) quebram em mais de uma linha quando não cabem, em vez de empurrar a página para o lado, e cada botão ocupa a sobra da sua linha com alvo de pelo menos 44 px. O console mantém o menu em folha lateral que já tinha e não ganha barra inferior, já que as duas soluções disputariam o mesmo papel. O que se garante é que o botão de menu continua no alcance no fim de uma tela longa, porque a barra do topo é fixa, que cada destino da folha tem pelo menos 44 px e que tocar num destino fecha a folha.

- **Provado**: `e2e/phone-rules.spec.ts` roda em Chrome com a API simulada no navegador, a 390 e a 360 px, sobre a lista de contas, o extrato e a prova de um lançamento, analytics, a fila de operações e o menu em folha, e passa o axe nos temas claro e escuro (WCAG 2 e 2.1, A e AA) sem violação. O teste mede que a página não rola de lado, que cada célula, horário e nome de conta cabe sem corte, que cada botão de filtro fica dentro da tela com 44 px de altura e que o rótulo de cada célula é o cabeçalho certo. No desktop, o mesmo arquivo confere que o cabeçalho da tabela continua visível e que o rótulo não aparece. Testes de unidade cobrem os `data-label`, os papéis da tabela e a moeda visível. Cada regra foi conferida com uma mutação: sem os `data-label`, com a moeda de volta em `hideOnSmall`, sem o bloco de reempilhamento, sem a quebra do `Segmented`, sem a quebra do detalhe do extrato e sem a quebra do nome da conta no razão, algum teste reprova.
- **Não provado**: Safari e Firefox, onde não se conferiu se o texto alternativo vazio do `content` cala o rótulo, leitor de tela de verdade, aparelho físico, larguras abaixo de 360 px e as telas de pedidos, estoque e privacidade, que não têm tabela nem lista com estado e ficaram de fora desta medição. O rótulo do eixo do gráfico de analytics ainda encosta na borda esquerda num celular, o que já acontecia antes e não foi tratado aqui.

## Comprovante que se copia e se imprime

O comprovante de uma transferência que terminou pode ser copiado como texto puro, num recibo de 46 colunas com as contas mascaradas, e impresso ou salvo em PDF numa folha A4 que só entra na página durante a impressão. A folha de estilo de impressão (`src/styles/print.css`) esconde a barra lateral, a barra do topo, as notificações e os diálogos, e a folha sai clara nos dois temas. O código de barras é desenhado a partir do código do comprovante. Os detalhes, as provas e o que falta provar estão em [Código de comprovante](CODIGO-DE-COMPROVANTE.md#um-comprovante-para-guardar).
