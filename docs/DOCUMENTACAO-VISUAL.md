# Documentação visual

Os diagramas deste repositório são gerados a partir de descrições em JSON, com ícones e cores do próprio console web. Cada diagrama lista no rodapé os arquivos de onde foi derivado.

| Diagrama | Onde aparece |
|---|---|
| Visão geral do sistema | README, ARQUITETURA.md |
| Escrita de uma conta (event sourcing) | ARQUITETURA.md |
| Leitura, projeções e notificações | ARQUITETURA.md, CACHE-QUENTE.md |
| Saga de transferência | ARQUITETURA.md |
| Outbox e inbox | DUAL-WRITE.md |
| Sessão, tokens e CSRF | AUTENTICACAO.md, BFF.md |
| Confirmação de e-mail | README, AUTENTICACAO.md, SEGURANCA-IDENTIDADE.md |
| Tempo real com SSE | README, TEMPO-REAL.md |
| Topologia de implantação (VPS pública no ar, compose, k3s e Azure) | README |
| Catálogo de ícones | este arquivo |

![Catálogo de ícones do projeto](imagens/diagramas/icons.png)

## Regenerar

```
make docs-visual          # SVG e PNG, precisa de Node 20+ e Chrome
make docs-visual-check    # sem Chrome: SVGs em dia e testes
```

Os fontes ficam em `docs/diagramas/fontes`, os SVG em `docs/diagramas` e os PNG em `docs/imagens/diagramas`. O CI roda `make docs-visual-check` e falha se um SVG estiver desatualizado em relação ao JSON, ou se um PNG não vier do SVG atual (`docs/diagramas/hashes.json`). Os PNG não são comparados byte a byte, porque a rasterização muda entre máquinas.

## Alterar um diagrama

Edite o JSON, rode `make docs-visual`, abra o PNG e confira. O build falha quando um texto passa da caixa, quando dois textos se sobrepõem ou quando um rótulo cai sobre uma caixa. Formatos, paleta e regras de ícone estão em `tools/docs-visual/README.md`.

Os rótulos dos diagramas estão em inglês, como os nomes no código. Sem travessões em nenhum texto.
