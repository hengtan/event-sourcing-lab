# Documentação visual

Os diagramas deste repositório são gerados a partir de descrições em JSON, com ícones e cores do próprio console web. Cada diagrama existe em inglês e em português, e lista no rodapé os arquivos de onde foi derivado.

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
| Confirmação de e-mail | README, AUTENTICACAO.md, SEGURANCA-IDENTIDADE.md | `email-confirmation.png`, `email-confirmation.pt.png` |
| Tempo real com SSE | README, TEMPO-REAL.md | `realtime-sse.png`, `realtime-sse.pt.png` |
| Topologia de implantação (VPS pública no ar, compose, k3s e Azure) | README | `deployment.png`, `deployment.pt.png` |
| Catálogo de ícones | este arquivo | `icons.png`, `icons.pt.png` |
| Um depósito, passo a passo (fluxo para iniciantes) | este arquivo | `a-deposit-step-by-step.png`, `a-deposit-step-by-step.pt.png` |
| Uma transferência e o que acontece quando ela falha (fluxo para iniciantes) | este arquivo | `a-transfer-and-what-happens-when-it-fails.png`, `a-transfer-and-what-happens-when-it-fails.pt.png` |
| Mapa das perguntas de entrevista | este arquivo | `interview-question-map.png`, `interview-question-map.pt.png` |
| Locatários e a porta do banco (BankingPort) | tour do site público, passo 5 | `tenant-and-bank-port.png`, `tenant-and-bank-port.pt.png` |
| Confiabilidade: idempotência, SLO e degradação | tour do site público, passo 6 | `reliability-guardrails.png`, `reliability-guardrails.pt.png` |
| Navegador sem tokens (BFF, cookie opaco, CSRF) | tour do site público, passo 7 | `browser-cookie-session.png`, `browser-cookie-session.pt.png` |
| Engenharia assistida por IA (AGENTS.md e MCP auditado) | tour do site público, passo 8 | `agent-guardrails.png`, `agent-guardrails.pt.png` |

## Fluxos para quem está começando

Três diagramas com poucas caixas e texto grande, para explicar sem entrar nos detalhes dos diagramas de sequência.

Um depósito, passo a passo:

![Um depósito, passo a passo](imagens/diagramas/a-deposit-step-by-step.pt.png)

English: ![A deposit, step by step](imagens/diagramas/a-deposit-step-by-step.png)

Uma transferência e o que acontece quando ela falha:

![Uma transferência, e o que acontece quando ela falha](imagens/diagramas/a-transfer-and-what-happens-when-it-fails.pt.png)

English: ![A transfer, and what happens when it fails](imagens/diagramas/a-transfer-and-what-happens-when-it-fails.png)

Mapa das perguntas de entrevista: cada pergunta aponta para o documento, o diagrama ou código e o teste onde mora a resposta. A última linha é de propósito a pergunta sobre o que não está pronto.

![Mapa das perguntas de entrevista](imagens/diagramas/interview-question-map.pt.png)

English: ![Interview question map](imagens/diagramas/interview-question-map.png)

## Catálogo de ícones

![Catálogo de ícones do projeto](imagens/diagramas/icons.pt.png)

English: ![Icon set of the project](imagens/diagramas/icons.png)

## Duas edições da documentação

O repositório publica duas edições, e as duas precisam ficar em dia.

| Edição | Pasta | Onde abre | Para quê |
|---|---|---|---|
| Pública | `docs-public/` | `/docs/` (e GitHub Pages) | tour curto em inglês e português, decisões, referência da API; é o que um visitante vê |
| De estudo | `docs-site/` (Docusaurus, `docs/` como fonte) | `/estudo/`, atrás de login | material denso, em português com espelho em inglês |

Regra de trabalho: toda mudança de comportamento ou de arquitetura atualiza a edição de estudo (o guia em `docs/` em português e o espelho em `docs-site/translations/en`, conferidos por `cd docs-site && npm run test:static`) **e** a página pública cujas fontes mudaram.

Como a edição pública não se desatualiza em silêncio:

- Cada página pública declara `sources:` no cabeçalho (arquivos ou pastas do repositório) e os hashes ficam em `docs-public/sources.lock.json`.
- `make docs-public-check` (e o CI) falha se uma fonte mudou e a página não foi revisada de novo, dizendo qual página e qual fonte.
- Depois de revisar ou editar a página (nos dois idiomas, `docs-public/content/en` e `docs-public/content/pt`), `make docs-public-ack` grava os hashes novos.
- Os testes de `docs-public/tests` barram termos de uso interno (empresas, vagas, preparação de entrevista), travessão, segredos e a senha da demo, e exigem a mesma lista de páginas, ids e fontes em inglês e português.
- Comandos: `make docs-public` (constrói em `docs-public/dist`), `make docs-public-check`, `make docs-public-ack` e `make docs-study` (edição de estudo local).
- A dica de credenciais da demo vem desligada. Para ligar uma linha de dica no build: `DOCS_PUBLIC_DEMO_HINT="texto" make docs-public`. Não coloque senha de verdade em arquivo versionado.

## Regenerar

```
make docs-visual          # SVG e PNG nos dois idiomas, precisa de Node 20+ e Chrome
make docs-visual-check    # sem Chrome: SVGs em dia e testes
```

Os fontes ficam em `docs/diagramas/fontes`, os SVG em `docs/diagramas` e os PNG em `docs/imagens/diagramas`. O CI roda `make docs-visual-check` e falha se um SVG estiver desatualizado em relação ao JSON, se um PNG não vier do SVG atual (`docs/diagramas/hashes.json`) ou se faltar a versão em português de algum diagrama. Os PNG não são comparados byte a byte, porque a rasterização muda entre máquinas.

## Alterar um diagrama

Edite o JSON, rode `make docs-visual`, abra os dois PNG (`nome.png` e `nome.pt.png`) e confira. O build falha quando um texto passa da caixa, quando dois textos se sobrepõem ou quando um rótulo cai sobre uma caixa. Texto em português é mais longo: se estourar, encurte a frase ou aumente a largura da caixa. Formatos, paleta e regras de ícone estão em `tools/docs-visual/README.md`.

## Rótulos em português

O texto do JSON é o inglês. O português fica no mesmo arquivo, num mapa `pt` no fim: a chave é o texto em inglês exatamente como aparece no diagrama e o valor é a tradução.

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

Regras:

- Textos de título, subtítulo, descrição, rótulos, detalhes, notas, legenda e etiquetas precisam ter tradução. Faltou uma, o build falha dizendo qual.
- Entradas do mapa que não casam com nenhum texto também falham, para a tradução não apodrecer quando o inglês muda.
- Nomes próprios de serviços e tecnologias (Redis, Kafka, Identity, BFF), números e identificadores em CamelCase ficam como estão sem precisar de entrada.
- O campo `code` (rotas, nomes de tipo, trechos) fica em inglês, a menos que seja uma frase em linguagem comum: aí entra no mapa.
- Mesmo texto em inglês tem a mesma tradução em todo o diagrama.
- O rodapé, a legenda padrão e os textos fixos ("Derivado de", "LEGENDA", "planejado, ainda não implantado") já vêm traduzidos.
- Sem travessões em nenhum texto, nem no JSON, nem no SVG gerado. Revise acentos e concordância.

Para listar os trechos de `code` que ficaram em inglês e conferir se algum é frase: `node tools/docs-visual/build.mjs untranslated`.

## Diagramas novos

Os formatos `flow` (cartões numerados com texto grande, até uns sete) e `matrix` (pergunta, documento, diagrama, teste) estão descritos em `tools/docs-visual/README.md`. Os nomes de arquivo citados no mapa de entrevista foram conferidos no repositório; se um documento ou teste mudar de nome, atualize o JSON e o mapa `pt`.
