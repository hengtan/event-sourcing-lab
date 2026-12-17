# AGENTS.md

Regras para qualquer agente de IA (Claude, Codex ou outro) que altere este repositório. Valem também para quem revisa o que o agente escreveu.

## Antes de mexer

- Leia o `README.md` e o `docs/ARQUITETURA.md`. As dependências entre camadas estão travadas por teste em `tests/Architecture`. Se um teste de arquitetura quebra, o desenho está errado, não o teste.
- Mudança pequena e uma coisa por vez. Não reformate arquivos que você não precisa tocar.

## Como compilar e testar

```bash
dotnet build EventSourcingLab.sln -warnaserror
dotnet test EventSourcingLab.sln --nologo --filter "Category!=TimingParity"
dotnet test tests/Integration/Lab.Identity.IntegrationTests --nologo --filter "Category=TimingParity"
```

- Os testes de paridade de tempo (`TimingParityTests`) comparam medianas de milissegundos e só valem com a máquina livre. Rode-os sozinhos, depois da solução, como o CI e o `make test` fazem.

- O build trata aviso como erro. Não suprima aviso para fazer passar: corrija a causa.
- Testes que dependem de EventStoreDB, Mongo, Postgres ou Kafka se pulam sozinhos quando a infraestrutura não está de pé. Um teste pulado não é um teste aprovado: diga qual foi pulado.
- Só afirme que algo funciona depois de rodar o teste que o prova. Se não rodou, diga que não rodou.

## Regras de dinheiro (não negociáveis)

- Valores monetários são `long` em unidade menor (centavos, pence). Nunca `double`, `float` nem `decimal` para saldo.
- Todo lançamento do razão soma zero. Quem cria `Journal` usa `Journal.Create`, que recusa o desbalanceado.
- Toda escrita que move dinheiro é idempotente: recebe `Idempotency-Key` e repetir não repete o efeito.
- O razão e o stream de eventos só crescem. Corrigir um erro é um lançamento novo que compensa, nunca editar nem apagar.
- Todo dado, comando e evento carrega o tenant. Uma consulta sem filtro de tenant é um defeito.

## Segurança

- Nenhum segredo no código, no teste, no log nem na mensagem de commit. Valores vêm de variável de ambiente (`.env`, que está no `.gitignore`).
- `scripts/secret-scan.sh --all` precisa passar. O gancho de pré-commit roda a mesma varredura nos arquivos em stage e recusa o commit em que a fonte de uma página pública mudou sem o `make docs-public-ack`. Ative com `make hooks`, e rode `make guardrails` para repetir na sua máquina o que o CI confere antes de construir qualquer imagem.
- Não registre e-mail, documento, token nem saldo em log ou em atributo de trace.
- Não desligue autenticação, validação de assinatura de webhook ou checagem de tenant para um teste passar. Use o token de teste.
- Ferramentas dadas a agentes (`Lab.AgentTools`) são somente leitura, com escopo mínimo e auditadas. Uma ferramenta nova que escreve exige decisão explícita do dono, não entra por conveniência.

## Estilo

- Sem comentários de linha no código. O nome do tipo e do método explicam; o porquê vai no `docs/`. Comentário de documentação XML só onde a regra de negócio não é óbvia.
- Sem travessão longo nos textos, nos docs nem nas mensagens de commit.
- Contratos em `contracts/openapi/` e tipos em `clients/typescript/src/generated/` são gerados: rode `make openapi` e `make client`, nunca edite à mão.
- Arquivos de teste ficam em `tests/`, nunca em `src/`.

## Escrita

Vale para todo texto de documentação, escrito por gente ou por agente: `docs/`, o espelho em inglês, `docs-public/content` e os README. A referência de voz são os portais de desenvolvedor de primeira linha: Stripe, GitHub e Vercel em inglês; Nubank, iFood e Mercado Livre/Mercado Pago em português.

- Cada idioma tem voz nativa e é escrito do zero, não traduzido. O português soa como um engenheiro brasileiro escreve; o inglês, como um engenheiro nativo escreve: voz ativa, "you", direto ao ponto.
- As frases se ligam com conectivos naturais ("por isso", "ou seja", "assim", "já que"; "so", "because", "which means"). Varie o ritmo, evite um fato por frase colado com ponto e mantenha uma ideia por parágrafo. Parágrafo explica, não empilha afirmações.
- Abra cada página dizendo o que o leitor ganha ou consegue fazer com ela.
- Título e rótulo nunca terminam em ponto, e não existe rótulo em negrito terminado em ponto seguido do texto (o "Como ler." ou "Quem usa." em negrito no começo do parágrafo). Use um título, uma lista ou uma frase completa.
- Termos técnicos consagrados ficam em inglês: endpoint, token, webhook, saga, outbox, payload, retry.
- Continuam valendo: sem travessão longo, nunca afirmar o que o repositório não prova, acentos e concordância revisados.
- Reescrever texto não muda fato, número, código, alvo de link, caminho de arquivo, código de erro, id de título nem as `sources` do frontmatter.

Antes e depois, tirados dos docs reais:

> Antes: "Esta é a página com que um desenho de sistema começa. O documento completo lista 21 requisitos funcionais e 22 não funcionais, cada um com o arquivo que o prova, e o backlog que os move. Aqui vai a versão curta."
>
> Depois: "Aqui você vê, numa página só, o que a plataforma faz, com que qualidade e o que ficou de fora. O documento completo detalha 21 requisitos funcionais e 22 não funcionais, e cada um aponta o arquivo que o prova e o item do backlog que o faz avançar."

> Before: "This is the page a system design opens with. The full document lists 21 functional and 22 non-functional requirements, each with the file that proves it, and the backlog that moves them. Here is the short version."
>
> After: "Start here to see what the platform does, how well it does it, and what it leaves out. The full document covers 21 functional and 22 non-functional requirements, and each one links to the file that proves it and the backlog item that moves it forward."

### Inglês escrito como inglês

O inglês do repositório não pode soar como tradução do português. Estes são os decalques que mais aparecem e a forma que um engenheiro nativo usaria:

| Escreva | Evite | Por quê |
|---|---|---|
| a API `returns 409`, `responds with 409`; "the response is 429" | `answers 409`, "the answer is 429" | em inglês, "answer" é atender a uma pergunta; uma API devolve um status |
| `rejects`, `declines`, "won't start"; o substantivo é `rejection` | `refuses`, `refusal`, "refuses to start" | "refuse" em inglês técnico soa como recusa de vontade, não como validação |
| `discrepancy`, `mismatch` | `divergence` | é o termo de conciliação em inglês |
| `append-only`, "only ever increases" | "only grows" | o termo consagrado |
| `enabled`, `disabled`, `required` | "switched on", "switched off", "needed" | é o vocabulário de configuração e de contrato |
| contrações (`doesn't`, `isn't`, `can't`) e "you" na prosa | "does not", "is not" em todo lugar, voz passiva sem sujeito | é como um portal de desenvolvedor fala com o leitor |
| botão e rótulo como verbo mais substantivo: "Open account", "Copy page" | substantivo solto ou frase inteira | o botão diz a ação que faz |
| "status" no texto da interface | "state" no texto da interface | "state" fica para máquina de estados no código e nos docs |

- Não afirme como exigido o que só está recomendado. Se nenhuma regra obriga um check, escreva que ele é "the check a rule would require", não que ele "is required".
- Uma frase longa encadeada com "and... while... and" vira duas.
- Nomes de código, códigos de erro, campos de API e nomes de teste ficam como estão, mesmo quando contêm `refused` ou `divergence`, porque mudar o texto não muda o contrato.

A checagem mecânica cobre as quatro primeiras linhas da tabela e, da quinta, só "switched on" e "switched off": `node docs-public/build/english.mjs lint` procura esses decalques na prosa do `README.md` e de `docs-public/content/en`, fora de código, alvo de link, id de título e caminho, e o teste `docs-public/tests/english.test.mjs` roda a mesma checagem no CI. "needed" e as demais linhas dependem de contexto e ficam com a revisão. Depois de reescrever prosa em inglês, rode `node docs-public/build/english.mjs facts origin/main`, que compara cada arquivo alterado com o ponto em que o branch saiu da base (o `git merge-base`, não a ponta dela, para que o que entrou na base depois não pareça perdido) e falha se um número, trecho de código, bloco cercado, alvo de link, id de título ou fonte do frontmatter sumiu ou mudou.

## Documentação: duas edições

- Toda mudança de comportamento ou de arquitetura atualiza os docs de estudo (`docs/` em pt-BR e o espelho em inglês) **e** a página pública cujas fontes mudaram (`docs-public/content/en` e `pt`, um arquivo por idioma, mesmos ids e mesmas fontes).
- Cada página pública declara `sources:` com arquivos do repositório. O CI falha quando uma fonte muda e a página não foi reconhecida de novo. Leia a página nos dois idiomas, edite se preciso, depois rode `make docs-public-ack`.
- A matriz Provado, Simulado e Não provado mora em `docs/MATRIZ-DE-PROVA.md` e `docs/en/PROOF-MATRIX.md`, com as mesmas linhas nos dois idiomas. O README mostra o produto na primeira tela, traz só o resumo de três linhas da matriz e tem um orçamento de linhas e palavras cobrado por `docs-public/tests/readme.test.mjs`, então material longo vai para `docs/` e ganha uma linha no índice (`docs/README.md` e `docs/en/README.md`).
- `make docs-public` gera o site público, `make docs-public-check` roda a checagem de fontes e os testes, `make docs-study` abre a edição de estudo (Docusaurus). A edição pública não cita empresa, processo seletivo, material pessoal de preparo, credencial nem número sem fonte.

## Decisões

- Uma mudança que escolhe entre alternativas registra a decisão em `docs-public/content/en/decisions.md` e no par em `pt`: o contexto, a escolha, o custo e, numa linha `@ruled-out`, a alternativa descartada, sempre que a página do tema der nome a ela.
- Uma decisão que deixou de valer não é reescrita nem apagada, porque o registro mostra o que se sabia quando ela foi tomada. Ela ganha `@superseded-by <slug>`, e a nova entra depois dela com `@supersedes <slug>` e a própria linha `@ruled-out`. O build recusa uma cadeia quebrada, e `docs-public/tests/markdown.test.mjs` confere que ela chega à página e à cópia em Markdown.

## Commits

- Mensagem no imperativo, em inglês, dizendo o que mudou e por quê.
- Commit sai no nome de quem pediu o trabalho. Sem linha de coautoria.
- Nunca faça push de segredo, de `.env` nem de dados de `infra/data/`.

## Quando parar e perguntar

- A tarefa pede apagar dados, reescrever histórico do git ou mexer em segredo.
- Um teste só passa se você enfraquecer uma regra deste arquivo.
- Você descobriu que uma garantia documentada não existe. Registre em `docs/` e avise, não esconda.
