---
title: Política de mudanças
lead: Como estas páginas continuam corretas quando o código muda.
sources:
  - AGENTS.md
  - docs/DOCUMENTACAO-VISUAL.md
---
Cada página lista os arquivos do repositório que serviram de base para ela, e um script guarda uma impressão digital desses arquivos. Quando algum deles muda, o gancho de pré-commit recusa o commit e o build falha até que alguém leia a página e confirme que ela continua certa ou a corrija.

Quem contribui segue a mesma regra: se uma mudança de comportamento ou de arquitetura mexe nas fontes de uma página, essa página é atualizada nos dois idiomas, na mesma série de commits.

Já a referência da API é gerada a partir dos contratos do repositório, ou seja, muda junto com eles sem esforço extra.

As telas do console na página inicial seguem a mesma regra. Um comando redesenha todas com os dados de demonstração que os testes de navegador usam, uma impressão digital guarda cada arquivo do console que as telas capturadas e o shell em volta delas executam, e o build falha quando um desses arquivos muda depois da captura. Os pacotes de terceiros ficam travados pelo lockfile e não entram nela.

Todo número que aparece aqui vem do repositório e cita a fonte. Se não dá para rastrear um número até um arquivo ou uma execução de testes, ele simplesmente fica de fora.

A página de Novidades reúne as mudanças relevantes por data e por módulo. Os itens marcados como não iniciados são lacunas conhecidas, e não promessas.

Uma decisão que deixa de valer nunca é reescrita. Quando outra toma o lugar dela, ela continua na página de Decisões, marcada como substituída e ligada à sucessora, e cada decisão diz qual alternativa descartou sempre que a página do tema der nome a ela.

Toda página também existe em Markdown no mesmo caminho, como `index.md`, com links, figuras e exemplos já resolvidos. O botão Copiar página copia esse texto, e o `llms.txt` na raiz da documentação lista todas as páginas nos dois idiomas, junto com o OpenAPI de cada serviço, então dá para levar uma página para outra ferramenta sem precisar raspar o HTML.
