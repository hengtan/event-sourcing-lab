<img src="../assets/icons/eventual.svg" width="56" align="right" alt="">

# Guia de design

Este guia define como a documentação, os ícones e as imagens do repositório devem parecer. A inspiração é a filosofia de Jony Ive e do design da Apple, em que a simplicidade nasce de muito cuidado, e não de pouca coisa.

## Princípios
1. Clareza: cada página responde uma pergunta. Se responde duas, são duas páginas.
2. Deferência: o conteúdo é o protagonista, então nada de moldura, sombra pesada ou enfeite competindo com ele.
3. Profundidade honesta: a hierarquia vem de tamanho, peso e espaço, não de cor berrante.
4. Restrição: uma cor de destaque, no máximo duas famílias de tipo e um raio de borda.
5. Cuidado no detalhe: alinhamento, espaçamento e consistência importam mais que quantidade.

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

Cada ícone usa uma cor só. Como os ícones usam `currentColor`, eles herdam o tema.

## Tipografia
- O sistema vem primeiro: SF Pro na Apple e Inter como alternativa fora dela. Código vai em SF Mono ou JetBrains Mono.
- Títulos usam peso 600 e o corpo, 400, com altura de linha de 1,5 no corpo.
- Nada de caixa alta gritada nem de travessão no texto.

## Iconografia (`assets/icons/`)
- A grade é de 64 por 64, com traço de 3, pontas e junções arredondadas e sem preenchimento.
- Cada ícone carrega um conceito só, com uma metáfora literal que se reconhece em 24 px.
- Todos têm o mesmo peso visual. Se um ícone parece mais pesado que os outros, simplifique.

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

Para ver todos de uma vez, abra `assets/icons/index.html`.

## Imagens
As imagens fotográficas ou ilustradas são geradas por você a partir dos prompts em `assets/prompts/IMAGENS.md`. Elas seguem a paleta acima, com fundo limpo, bastante espaço vazio, luz suave e um único objeto ou ideia por imagem. Salve cada uma em `assets/images/` e referencie nos documentos.

## Documentação
- Comece pelo título e uma frase de resumo, e só depois venha o conteúdo.
- Use tabela para comparar, lista para sequência e diagrama para fluxo.
- Escreva parágrafos curtos, com uma ideia por parágrafo.
- Faça os diagramas em Mermaid dentro do próprio markdown, para que sejam versionados junto.
