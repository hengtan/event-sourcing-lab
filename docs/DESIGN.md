<img src="../assets/icons/eventual.svg" width="56" align="right" alt="">

# Guia de design

Inspirado na filosofia de Jony Ive e do design da Apple: simplicidade como resultado de muito cuidado, não de pouca coisa. Vale para a documentação, os ícones e as imagens.

## Princípios
1. **Clareza.** Cada página responde uma pergunta. Se tem duas, são duas páginas.
2. **Deferência.** O conteúdo é o protagonista. Nada de moldura, sombra pesada ou enfeite que compita com ele.
3. **Profundidade honesta.** Hierarquia por tamanho, peso e espaço, não por cor berrante.
4. **Restrição.** Uma cor de destaque, no máximo duas famílias de tipo, um raio de borda.
5. **Cuidado no detalhe.** Alinhamento, espaçamento e consistência importam mais que quantidade.

## Cor
| Uso | Valor |
|-----|-------|
| Destaque (ação, evento) | `#0A84FF` |
| Sucesso (compensação ok) | `#30D158` |
| Alerta (consistência eventual) | `#FF9F0A` |
| Erro (falha, pivot violado) | `#FF453F` |
| Texto | `#1D1D1F` |
| Texto secundário | `#6E6E73` |
| Fundo | `#FFFFFF` e `#F5F5F7` |
| Fundo escuro | `#000000` e `#1D1D1F` |

Uma cor por ícone. Os ícones usam `currentColor`, então herdam o tema.

## Tipografia
- Sistema primeiro: SF Pro (Apple), com Inter como alternativa fora da Apple. Código em SF Mono ou JetBrains Mono.
- Títulos em peso 600, corpo em 400. Linha de corpo a 1,5.
- Sem caixa alta gritada. Sem travessão no texto.

## Iconografia (`assets/icons/`)
- Grade de 64 por 64, traço de 3, pontas e junções arredondadas, sem preenchimento.
- Um conceito por ícone, metáfora literal e reconhecível em 24 px.
- Mesmo peso visual em todos. Se um ícone parece mais pesado, simplifique.

| Arquivo | Conceito |
|---------|----------|
| event.svg | Evento imutável |
| stream.svg | Stream de eventos |
| snapshot.svg | Snapshot |
| projection.svg | Projection |
| cqrs.svg | Escrita e leitura separadas |
| eventstore.svg | Banco de eventos |
| replay.svg | Event replay |
| timetravel.svg | Time travel |
| eventual.svg | Consistência eventual |
| saga.svg | Saga |
| orchestrator.svg | Orquestração |
| choreography.svg | Coreografia |
| compensation.svg | Ação compensatória |
| pivot.svg | Pivot, ponto sem volta |
| outbox.svg | Outbox |

Visualize todos em `assets/icons/index.html`.

## Imagens
As imagens fotográficas ou ilustradas são geradas por você a partir dos prompts em `assets/prompts/IMAGENS.md`. Regras: fundo limpo, muito espaço vazio, luz suave, um único objeto ou ideia por imagem, paleta acima. Salve em `assets/images/` e referencie nos documentos.

## Documentação
- Título, uma frase de resumo, depois o conteúdo.
- Tabelas para comparar, listas para sequências, diagramas para fluxo.
- Parágrafos curtos. Uma ideia por parágrafo.
- Diagramas em Mermaid dentro do próprio markdown, para versionar junto.
