# Documentação visual

Aqui você descobre onde está cada diagrama do repositório, como regenerá-los e como manter as duas edições da documentação em dia. Os diagramas são gerados a partir de descrições em JSON, com os ícones e as cores do próprio console web, e cada um existe em inglês e em português, com os arquivos de origem listados no rodapé.

## Os diagramas

Cada linha tem duas imagens: `nome.png` em inglês e `nome.pt.png` em português (SVG com o mesmo nome em `docs/diagramas`).

| Diagrama | Onde aparece | Imagens |
|---|---|---|
| Visão geral do sistema | README, ARQUITETURA.md | `system-overview.png`, `system-overview.pt.png` |
| Escrita de uma conta (event sourcing) | ARQUITETURA.md | `account-write-path.png`, `account-write-path.pt.png` |
| Leitura, projeções e notificações | ARQUITETURA.md, CACHE-QUENTE.md | `account-read-path.png`, `account-read-path.pt.png` |
| Saga de transferência | ARQUITETURA.md | `transfer-saga.png`, `transfer-saga.pt.png` |
| Outbox e inbox | DUAL-WRITE.md | `checkout-outbox.png`, `checkout-outbox.pt.png` |
| Sessão, tokens e CSRF | AUTENTICACAO.md, BFF.md | `auth-session.png`, `auth-session.pt.png` |
| Confirmação de e-mail | AUTENTICACAO.md, SEGURANCA-IDENTIDADE.md, com link no índice da documentação | `email-confirmation.png`, `email-confirmation.pt.png` |
| Tempo real com SSE | TEMPO-REAL.md, com link no índice da documentação | `realtime-sse.png`, `realtime-sse.pt.png` |
| Topologia de implantação (VPS pública no ar, compose, k3s e Azure) | README | `deployment.png`, `deployment.pt.png` |
| Catálogo de ícones | este arquivo | `icons.png`, `icons.pt.png` |
| Um depósito, passo a passo (fluxo para iniciantes) | este arquivo | `a-deposit-step-by-step.png`, `a-deposit-step-by-step.pt.png` |
| Uma transferência e o que acontece quando ela falha (fluxo para iniciantes) | este arquivo | `a-transfer-and-what-happens-when-it-fails.png`, `a-transfer-and-what-happens-when-it-fails.pt.png` |
| Locatários e a porta do banco (BankingPort) | tour do site público, passo 5 | `tenant-and-bank-port.png`, `tenant-and-bank-port.pt.png` |
| Confiabilidade: idempotência, SLO e degradação | tour do site público, passo 6 | `reliability-guardrails.png`, `reliability-guardrails.pt.png` |
| Navegador sem tokens (BFF, cookie opaco, CSRF) | tour do site público, passo 7 | `browser-cookie-session.png`, `browser-cookie-session.pt.png` |
| Engenharia assistida por IA (AGENTS.md e MCP auditado) | tour do site público, passo 8 | `agent-guardrails.png`, `agent-guardrails.pt.png` |

## Fluxos para quem está começando

Estes dois diagramas têm poucas caixas e texto grande, para explicar o fluxo sem entrar nos detalhes dos diagramas de sequência.

Um depósito, passo a passo:

![Um depósito, passo a passo](imagens/diagramas/a-deposit-step-by-step.pt.png)

English: ![A deposit, step by step](imagens/diagramas/a-deposit-step-by-step.png)

Uma transferência e o que acontece quando ela falha:

![Uma transferência, e o que acontece quando ela falha](imagens/diagramas/a-transfer-and-what-happens-when-it-fails.pt.png)

English: ![A transfer, and what happens when it fails](imagens/diagramas/a-transfer-and-what-happens-when-it-fails.png)

## Catálogo de ícones

![Catálogo de ícones do projeto](imagens/diagramas/icons.pt.png)

English: ![Icon set of the project](imagens/diagramas/icons.png)

## Duas edições da documentação

O repositório publica duas edições, e as duas precisam ficar em dia.

| Edição | Pasta | Onde abre | Para quê |
|---|---|---|---|
| Pública | `docs-public/` | `/docs/` (e GitHub Pages) | tour curto em inglês e português, decisões, referência da API; é o que um visitante vê |
| De estudo | `docs-site/` (Docusaurus, `docs/` como fonte) | `/estudo/`, atrás de login | material denso, em português com espelho em inglês |

A regra de trabalho é que toda mudança de comportamento ou de arquitetura atualiza a edição de estudo (o guia em `docs/` em português e o espelho em `docs-site/translations/en`, conferidos por `cd docs-site && npm run test:static`) **e** a página pública cujas fontes mudaram.

Para que a edição pública não fique desatualizada em silêncio, o repositório faz o seguinte:

- Cada página pública declara `sources:` no cabeçalho (arquivos ou pastas do repositório) e os hashes ficam em `docs-public/sources.lock.json`.
- `make docs-public-check` (e o CI) falha se uma fonte mudou e a página não foi revisada de novo, dizendo qual página e qual fonte.
- Depois de revisar ou editar a página (nos dois idiomas, `docs-public/content/en` e `docs-public/content/pt`), `make docs-public-ack` grava os hashes novos.
- Os testes de `docs-public/tests` barram termos de uso interno (empresas, processos seletivos e material pessoal de preparo), travessão, segredos e a senha da demo, e exigem a mesma lista de páginas, ids e fontes em inglês e português.
- O `docs-public/tests/english.test.mjs` barra, na prosa em inglês do `README.md` e de `docs-public/content/en`, os decalques mecânicos listados no `AGENTS.md` (uma API que "answers 409", "refuses", "divergence", "only grows", "switched on"), sem olhar código, nome de teste, alvo de link, id de título nem caminho, já que códigos de erro como `explain_divergence` são contrato e não mudam. Depois de uma passada de reescrita, `node docs-public/build/english.mjs facts origin/main` compara cada arquivo alterado com o ponto em que o branch saiu da base (o `git merge-base`) e falha se um número, trecho de código, bloco cercado, alvo de link, id de título ou fonte do frontmatter sumiu ou mudou. O teste prova a regra e o comparador com exemplos, prova num repositório git temporário que uma base que andou depois do branch não vira perda falsa, e prova que o README e as páginas públicas em inglês estão limpos hoje; ele não julga fluência, que continua sendo trabalho de revisão, nem cobre `docs/en` e `docs-site/translations/en`, que ainda não passaram pela reescrita.
- Cada página pública também sai em Markdown no mesmo caminho, como `index.md` (por exemplo `/docs/pt/decisions/index.md`), com links, figuras, exemplos e operações já resolvidos. O botão Copiar página copia esse texto, pedindo a área de transferência ainda dentro do clique com um `ClipboardItem` que espera o download, porque o Safari no macOS e no iOS recusa a escrita depois que o clique termina; sem `ClipboardItem`, ele baixa o texto e usa `writeText`, e quando a cópia falha o botão diz isso em vez de ficar calado. O teste de navegador roda só no Chrome, então ele prova a ordem das chamadas e o estado de falha, não o comportamento do Safari em si. O menu ao lado do botão abre a cópia, e o `/docs/llms.txt` lista todas as páginas nos dois idiomas, com o lead de cada uma, mais um OpenAPI por serviço e idioma. O `docs-public/tests/markdown.test.mjs` exige a cópia de cada página, links que levam a um arquivo do build e nenhuma sintaxe do build sobrando, e a guarda de conteúdo também varre os `.md` e o `llms.txt`. A imagem `docs` serve os dois com o tipo certo, e o CI confere isso na imagem construída.
- O registro de decisões (`docs-public/content/*/decisions.md`) mostra, em cada decisão, a alternativa descartada quando a página do tema dá nome a ela. Uma decisão que deixou de valer não é reescrita: fica marcada como substituída e aponta para a sucessora, que aponta de volta, e o build recusa uma cadeia quebrada. A regra completa está no `AGENTS.md`.
- Comandos: `make docs-public` (constrói em `docs-public/dist`), `make docs-public-check`, `make docs-public-ack` e `make docs-study` (edição de estudo local).
- A dica de credenciais da demo vem desligada. Para ligar uma linha de dica no build, rode `DOCS_PUBLIC_DEMO_HINT="texto" make docs-public`, mas nunca coloque senha de verdade em arquivo versionado.

## Capturas do console na home pública

A home da edição pública tem a seção "Veja funcionando" ("See it running" em inglês), com três telas do console: uma conta, uma transferência concluída e uma transferência que se desfez, cada uma nas duas línguas e nos dois temas. As imagens ficam em `docs/imagens/console/<idioma>/` e nunca são editadas à mão.

```
make screenshots          # redesenha as 12 capturas com os dados fixos dos testes e grava o lock
make screenshots-check    # confere se alguma tela capturada mudou depois da captura
```

O `make screenshots` não precisa da pilha: ele sobe só o servidor de desenvolvimento do console, numa porta própria (`LAB_CAPTURE_PORT`, 5179 por padrão) e com `VITE_LAB_COMMERCE=off`, como na demo pública. O `docs-public/tests/captures.test.mjs` roda com os outros testes da edição pública e falha quando uma tela capturada muda sem captura nova. Depois de capturar, rode `make docs-public-ack`, porque a pasta é fonte da home. Como a impressão digital funciona e por que as imagens não são comparadas pixel a pixel está no [pipeline de CI](PIPELINE-DE-CI.md).

## Regenerar

```
make docs-visual          # SVG e PNG nos dois idiomas, precisa de Node 20+ e Chrome
make docs-visual-check    # sem Chrome: SVGs em dia e testes
```

Os fontes ficam em `docs/diagramas/fontes`, os SVG em `docs/diagramas` e os PNG em `docs/imagens/diagramas`. O CI roda `make docs-visual-check` e falha se um SVG estiver desatualizado em relação ao JSON, se um PNG não vier do SVG atual (`docs/diagramas/hashes.json`) ou se faltar a versão em português de algum diagrama. Os PNG não são comparados byte a byte, já que a rasterização muda de uma máquina para outra.

## Alterar um diagrama

Edite o JSON, rode `make docs-visual`, abra os dois PNG (`nome.png` e `nome.pt.png`) e confira o resultado. O build falha quando um texto passa da caixa, quando dois textos se sobrepõem ou quando um rótulo cai sobre uma caixa. Como o texto em português costuma ser mais longo, se ele estourar, encurte a frase ou aumente a largura da caixa. Formatos, paleta e regras de ícone estão em `tools/docs-visual/README.md`.

## Rótulos em português

O texto do JSON é o inglês, e o português fica no mesmo arquivo, num mapa `pt` no fim. A chave é o texto em inglês exatamente como aparece no diagrama, e o valor é a tradução.

```json
{
  "title": "Account write path: one command, one append",
  "nodes": [{ "id": "api", "title": "Accounts API", "detail": "load, decide, save" }],
  "pt": {
    "Account write path: one command, one append": "Caminho de escrita da conta: um comando, um append",
    "Accounts API": "API de contas",
    "load, decide, save": "carrega, decide, salva"
  }
}
```

As regras são estas:

- Textos de título, subtítulo, descrição, rótulos, detalhes, notas, legenda e etiquetas precisam ter tradução. Se faltar uma, o build falha e diz qual.
- Entradas do mapa que não casam com nenhum texto também falham, para a tradução não apodrecer quando o inglês muda.
- Nomes próprios de serviços e tecnologias (Redis, Kafka, Identity, BFF), números e identificadores em CamelCase ficam como estão sem precisar de entrada.
- O campo `code` (rotas, nomes de tipo, trechos) fica em inglês, a menos que seja uma frase em linguagem comum, e nesse caso entra no mapa.
- O mesmo texto em inglês tem a mesma tradução em todo o diagrama.
- O rodapé, a legenda padrão e os textos fixos ("Derivado de", "LEGENDA", "planejado, ainda não implantado") já vêm traduzidos.
- Sem travessões em nenhum texto, nem no JSON, nem no SVG gerado. Revise acentos e concordância.

Para listar os trechos de `code` que ficaram em inglês e conferir se algum é frase, rode `node tools/docs-visual/build.mjs untranslated`.

## Diagramas novos

Os formatos `flow` (cartões numerados com texto grande, até uns sete) e `matrix` (pergunta, documento, diagrama, teste) estão descritos em `tools/docs-visual/README.md`. Num diagrama `matrix`, confira no repositório cada nome de arquivo citado, e se um documento ou teste mudar de nome, atualize o JSON e o mapa `pt`.
