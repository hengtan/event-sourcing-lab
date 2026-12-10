---
name: bank-ui
description: Design e revisão de telas de banco e pagamentos (console web). Use ao criar ou criticar qualquer tela de saldo, extrato, conta, cartão, transferência ou operação. Aplica as referências de docs/DESIGN-REFERENCES.md, o estilo de sistema Apple e as regras de acessibilidade do projeto.
---

# bank-ui

Antes de desenhar, leia `docs/DESIGN-REFERENCES.md` e `PRODUCT.md`. Não desenhe no escuro: se a tela não tem referência observada, vá olhar uma (Mercury para web logada, Nubank, Monzo, Wise para tom).

## Regras

1. **Saldo sem moldura.** Valor grande, centavos a 55% do tamanho em cinza, rótulo pequeno em maiúsculas. Nada de cartão gigante com gradiente.
2. **Lista antes de cartão.** Contas e movimentações são linhas com hairline: nome e subtítulo à esquerda, valor à direita, alinhado e tabular.
3. **Abas sublinhadas** para visões. Pílula preenchida só para filtro.
4. **Um acento.** Azul do sistema para ação e seleção. Verde e vermelho só para entrada e saída, com sinal e ícone.
5. **Tipografia de sistema**, escala fixa e curta (12, 13, 15, 20, 32, 48). Sem serifa e sem fonte de display em dado.
6. **Escuro com tom** (`#0b0c10`), nunca `#000`. Neutros levemente azulados.
7. **Estado vazio ensina.** Conta sem movimento mostra uma frase e a ação, não blocos zerados.
8. **Movimento só para estado.** 150 a 250 ms. Sem coreografia de entrada.
9. **Dinheiro sempre por `formatMoney`.** Nunca concatene símbolo.

## Antes de dar por pronto

- Capture a tela em claro e escuro, tela cheia, e **olhe a imagem**.
- Rode `npm run check`, `npm test` e `npx playwright test` em `clients/web` (axe AA nos dois temas).
- Compare com a referência. Se alguém disser "feio", reabra a referência antes de ajustar CSS.

## Limites conhecidos

Telas logadas do Nubank, C6 e Revolut não são acessíveis por Chrome headless. Peça prints ao dono do projeto.
