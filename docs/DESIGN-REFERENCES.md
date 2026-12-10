# Referências de design: banco e pagamentos

Estudo feito olhando as próprias páginas dos bancos em Chrome headless, e não de memória.

## O que foi possível ver e o que não foi

| Fonte | Resultado | Uso |
|---|---|---|
| Mercury | Mostra a interface real de um banco na web (lista de contas, saldo, abas, busca) | Principal referência para o console |
| Nubank | Marca forte, tipografia grande e arredondada, um único roxo | Referência de tom e de CTA |
| Monzo | Botões em pílula escura, títulos pesados, cartões coloridos | Referência de botão e de acento |
| Wise | Verde comprometido, numerais enormes, ícones em círculo | Referência de ícone e de dado em destaque |
| N26 | Verde-petróleo contido, muito respiro | Referência de restrição |
| Minimal Gallery, filtro Finance | Beacon, Greenlight, Old Tom Capital | Referência de tom editorial |
| C6 Bank, Revolut | Bloqueados por verificação anti-robô do Cloudflare. Não foram contornados | Sem observação direta |
| Telas logadas do Nubank, C6, Revolut | Só existem dentro dos apps | Precisam de prints seus ou de um acervo como Mobbin |

Honestidade: sites de banco mostram marketing. A tela logada só aparece de verdade no Mercury, então a base é ele.

## O que foi extraído

1. **Saldo é o herói, sem cartão em volta.** Valor grande, centavos menores e em cinza (`R$3.600` e `,70`), rótulo pequeno em maiúsculas.
2. **Números secundários em linha**, ao lado do saldo, e não em caixas coloridas (Available, Pending deposits, Pending transfers no Mercury).
3. **Contas e movimentações em lista**, com linha fina entre itens: nome e subtítulo à esquerda, valor alinhado à direita. Cartão com gradiente só para um cartão físico.
4. **Abas sublinhadas** para trocar de visão (Mercury accounts, Linked accounts). Pílula preenchida só para filtro de lista.
5. **Um acento só.** Nubank roxo, Wise verde, Monzo coral. Aqui, o azul do sistema para ação e seleção, e nada mais colorido.
6. **Entrada em verde e saída em vermelho**, sempre com sinal e ícone, nunca só pela cor.
7. **Escuro com tom**, não preto puro. Mercury usa um azul-grafite. Aqui, `#0b0c10` para o fundo.
8. **Busca ou comando no topo** ("Search or jump to"). O console tem ⌘K.
9. **Estado vazio que ensina.** Conta zerada diz o que fazer, e não mostra blocos de "R$ 0,00".
10. **Tipografia de sistema** (SF Pro). Serifa foi testada e descartada: parece convite, não banco.

## Erros que este estudo corrigiu

- Cartão gigante escuro com o saldo (parecia anúncio, não extrato).
- Barra deslizante de tempo como protagonista (banco usa um seletor de data).
- Caixas coloridas para entradas e saídas.
- Fundo preto puro.
- Título em serifa e animação de entrada em tela de trabalho.
