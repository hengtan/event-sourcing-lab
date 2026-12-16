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

Todo número que aparece aqui vem do repositório e cita a fonte. Se não dá para rastrear um número até um arquivo ou uma execução de testes, ele simplesmente fica de fora.

A página de Novidades reúne as mudanças relevantes por data e por módulo. Os itens marcados como não iniciados são lacunas conhecidas, e não promessas.
