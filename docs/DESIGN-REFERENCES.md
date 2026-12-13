# Referências de design: banco e pagamentos

Este estudo explica de onde vêm as escolhas visuais do console. Ele foi feito abrindo as próprias páginas dos bancos em Chrome headless, e não de memória.

## O que foi possível ver e o que não foi

| Fonte | Resultado | Uso |
|---|---|---|
| Mercury | Mostra a interface real de um banco na web (lista de contas, saldo, abas, busca) | Principal referência para o console |
| Nubank | Marca forte, tipografia grande e arredondada, um único roxo | Referência de tom e de CTA |
| Monzo | Botões em pílula escura, títulos pesados, cartões coloridos | Referência de botão e de acento |
| Wise | Verde comprometido, numerais enormes, ícones em círculo | Referência de ícone e de dado em destaque |
| N26 | Verde-petróleo contido, muito respiro | Referência de restrição |
| Minimal Gallery, filtro Finance | Beacon, Greenlight, Old Tom Capital | Referência de tom editorial |
| C6 Bank, Revolut | Bloqueados pela verificação anti-robô do Cloudflare, que não foi contornada | Sem observação direta |
| Telas logadas do Nubank, C6, Revolut | Só existem dentro dos apps | Dependem de prints seus ou de um acervo como Mobbin |

Vale ser honesto sobre o limite: site de banco mostra marketing. A tela logada só aparece de verdade no Mercury, por isso a base é ele.

## O que foi extraído

1. O saldo é o herói e não fica dentro de um cartão. O valor vem grande, com os centavos menores e em cinza (`R$3.600` e `,70`), e um rótulo pequeno em maiúsculas.
2. Os números secundários ficam em linha, ao lado do saldo, e não em caixas coloridas (Available, Pending deposits, Pending transfers no Mercury).
3. Contas e movimentações aparecem em lista, com uma linha fina entre os itens: nome e subtítulo à esquerda, valor alinhado à direita. Cartão com gradiente fica reservado para um cartão físico.
4. Abas sublinhadas trocam de visão (Mercury accounts, Linked accounts), e a pílula preenchida serve só para filtro de lista.
5. Existe um acento só. O Nubank usa roxo, o Wise verde e o Monzo coral. Aqui é o azul do sistema para ação e seleção, e nada mais colorido.
6. Entrada aparece em verde e saída em vermelho, sempre com sinal e ícone, nunca só pela cor.
7. O escuro tem tom e não é preto puro. O Mercury usa um azul-grafite, e aqui o fundo é `#0b0c10`.
8. A busca ou o comando fica no topo ("Search or jump to"), e no console isso é o ⌘K.
9. O estado vazio ensina. Uma conta zerada diz o que fazer, em vez de mostrar blocos de "R$ 0,00".
10. A tipografia é a do sistema (SF Pro). A serifa foi testada e descartada, porque parece convite, não banco.

## Erros que este estudo corrigiu

- Um cartão gigante e escuro com o saldo, que parecia anúncio e não extrato.
- Uma barra deslizante de tempo como protagonista, quando banco usa um seletor de data.
- Caixas coloridas para entradas e saídas.
- Fundo preto puro.
- Título em serifa e animação de entrada numa tela de trabalho.
