# Roadmap de produto

Este roadmap leva o lab de "projeto de estudo" para "produto": uma plataforma bancária multi-tenant, em português e inglês, com as integrações simuladas de forma honesta. Ele substitui as fases 12 a 18 do [ROADMAP](ROADMAP.md).

## Resposta curta

Quase tudo pode ser simulado, e isso é o jeito normal de trabalhar nesse tipo de sistema. O que muda é o que cada simulação consegue provar.

| Item | Dá para simular? | Como |
|---|---|---|
| Azure Service Bus | Sim | simulação própria com a mesma semântica, ou o emulador oficial da Microsoft como opção |
| Plaid e Open Banking | Sim | simulação no formato da API, ou o Sandbox gratuito do Plaid com chaves de teste suas |
| Stripe | Sim | simulação, ou o modo de teste do Stripe com chaves suas |
| Core banking e BaaS | Sim, só simulado | serviço de banco falso em container, com webhooks assinados e falhas programáveis |
| KYC e KYB | Sim, só simulado | provedor falso com webhook de resultado |
| Rede de cartão | Sim, só simulado | mensagens de autorização, compensação e liquidação simuladas |
| Keycloak | Não precisa: roda de verdade | container local |
| Postgres, EventStoreDB, Kafka | Não precisa: rodam de verdade | já estão no lab |
| Servidor MCP e práticas de agentes | Não precisa: é código nosso | testável de ponta a ponta |
| Nuvem Azure | Não dá para provar | desenho e arquivos de infraestrutura, sem implantação |

## A regra: três níveis por integração

Toda integração externa fica atrás de uma porta, com adaptadores intercambiáveis por configuração.

1. **Simulado.** É o padrão. Roda no CI, não pede conta nem chave, e é determinístico.
2. **Sandbox do fornecedor.** Opcional. Usa chaves de teste que você mesmo cria e guarda no `.env`, nunca no repositório. A mesma suíte de testes roda aqui.
3. **Produção.** Nunca afirmamos. O README diz isso com todas as letras.

A suíte de contrato da porta roda contra todos os níveis disponíveis. Se o simulado e o sandbox passam nos mesmos testes, a simulação é confiável. Se só o simulado passa, dizemos "simulado".

## Matriz: o que cada simulação prova

| Integração | O que provamos | O que NÃO provamos | Como ficamos seguros |
|---|---|---|---|
| Service Bus (simulação própria) | nosso código aguenta entrega at-least-once, bloqueio e devolução da mensagem, fila de mensagens mortas, deduplicação, mensagem agendada | limite de vazão, expiração real do bloqueio, regras de cobrança e de cota do Azure | os mesmos testes de contrato rodam em Kafka e na simulação, então o código não depende de um broker |
| Service Bus (emulador oficial) | comportamento do protocolo AMQP real | o que o emulador não implementa. A lista de limitações precisa ser conferida na [documentação oficial](https://learn.microsoft.com/en-us/azure/service-bus-messaging/overview-emulator); um artigo de terceiros cita sessões, regras de assinatura e fila de mortas como ausentes, sem confirmação | perfil opcional do compose. Pede um container de SQL junto e bastante memória, então só sobe sozinho |
| Plaid (simulação) | nosso consumo de `/transactions/sync` com cursor, adicionados, modificados e removidos, e reentrega de webhook | instituições reais, fluxo OAuth dos bancos, limites e erros reais | adaptador com o formato oficial das respostas, mais o Sandbox do Plaid como nível 2 |
| Plaid (Sandbox) | a API real com dados de teste. O ambiente é gratuito, com usuário de teste e histórico de transações realista | bancos de verdade | você cria a conta no Plaid e coloca as chaves no `.env`. Eu não crio conta por você |
| Stripe | pagamento, estorno e webhook com assinatura verificada de verdade | cartões reais, disputas, regras de cada país | modo de teste do Stripe como nível 2, com o Stripe CLI para encaminhar webhooks |
| Core banking e BaaS | nossos fluxos de depósito, saque, estorno, webhooks fora de ordem e duplicados, falhas e tempo esgotado | prazos reais de liquidação, janelas de corte, formatos reais de arquivo de conciliação, limites de taxa | serviço falso com chaves de caos: atraso, duplicata, ordem trocada, erro 5xx, queda no meio |
| KYC e KYB | máquina de estado de onboarding, resultado assíncrono, revisão manual | precisão de verificação de documento, regras regulatórias por país | provedor falso com resultados aprovado, recusado e pendente |
| Rede de cartão | ciclo autorização, compensação, liquidação e estorno, com valores que mudam entre as etapas | certificação com a bandeira, formato ISO 8583 real | mensagens simuladas e testes de propriedade sobre o razão |
| Azure | nada. Sem conta, não há como provar | implantação, rede, identidade gerenciada, custo | desenho e Bicep compilados e verificados pelo linter no CI, descritos como "não implantados" |

## Como saber que funciona sem o real

1. **Teste de contrato compartilhado.** Uma suíte por porta, executada contra o simulado e, quando houver chave, contra o sandbox.
2. **Caos no simulado.** Duplicata, ordem trocada, atraso, erro 5xx, tempo esgotado e queda no meio do caminho, com a pergunta de sempre: o razão continua fechando?
3. **Testes de propriedade no razão.** Para qualquer sequência de operações, a soma dos lançamentos é zero, nenhuma conta contábil fica negativa por bug, e repetir uma chave não muda nada.
4. **Fixtures vindas da documentação oficial** de cada fornecedor, não inventadas por nós. O lab já aprendeu essa lição: um simulado com formato inventado passou teste e quebrou no serviço real.
5. **Matriz Provado, Simulado e Não provado** publicada no README. Numa entrevista, dizer isso com clareza vale mais do que fingir.

## Fases

Cada fase termina com algo que se prova por teste. Tamanho: P (poucos dias), M (cerca de uma semana), G (mais de uma semana).

### Fase 12. Multi-tenant e Keycloak (G) [concluída, ver MULTITENANCY.md]
- Tenant no token, no comando, no evento, no stream e na projeção
- Configuração hierárquica: padrão da plataforma, depois do tenant, depois do produto (moeda, fuso, regras de KYC, limites)
- Três tenants de demonstração: Reino Unido (GBP, Europe/London), Estados Unidos (USD, America/New_York) e Brasil (BRL, America/Sao_Paulo)
- Keycloak em container, validação por JWKS, papéis de cliente, operador e administrador
- **Prova:** teste de isolamento em que um tenant nunca lê nem escreve no outro, inclusive por id adivinhado

### Fase 13. Front de produto e inglês (M) [concluída em parte]
Feito: marca num arquivo (`src/brand.ts`), português e inglês com seletor e preferência salva, moeda e data pelo tenant, `lang` do documento, navegação por papel com o interruptor de detalhes de engenharia, escolha do banco no cadastro, dados de demonstração (`make seed`) e teste de paridade das chaves. Fica para as próximas fases: telas de depósito e cartão (14), fila de conciliação e razão do operador (16), tela de tenants do administrador, extrato exportável e esqueletos de carregamento.
Detalhado na seção seguinte. Depende da configuração de tenant da Fase 12.
- **Prova:** toda chave de texto existe nos dois idiomas, o axe passa em ambos, e o teste ponta a ponta percorre o fluxo em inglês

### Fase 14. Razão como fonte da verdade e depósito a prazo (G) [concluída, ver LEDGER.md]
- Serviço de razão em Postgres, lançamentos append-only com invariante de partidas dobradas
- Depósito a prazo como agregado: aberto, financiado, ativo, vencido, resgatado, com recompensa antecipada de comerciante
- Cartão com autorização, captura, liquidação e estorno como estados explícitos
- **Prova:** testes de propriedade (soma zero, nunca negativo) e reconstrução do saldo só a partir dos lançamentos

### Fase 15. Banco simulado e webhooks (M) [concluída, ver BANCO-SIMULADO.md]
- Porta neutra de provedor e um serviço de banco falso em container
- Webhook com assinatura, deduplicação por id do provedor e reentrega fora de ordem
- Retry com recuo e circuit breaker nas chamadas de saída
- **Prova:** com o caos ligado, nenhum dinheiro some nem se duplica

### Fase 16. Conciliação externa e fila de operações (M) [concluída, ver OPERACOES.md]
- Importar extrato externo, casar com o razão e classificar a divergência
- Fila de operações com dono e prazo, e mensagens mortas roteadas para ela
- Tela no console de operações
- **Prova:** uma divergência provocada aparece na fila, ganha dono e fecha dentro do prazo

### Fase 17. Mensageria neutra e Service Bus simulado (M) [concluída, ver MENSAGERIA.md]
- Interface de mensageria com adaptadores Kafka e Service Bus simulado
- Mesma suíte de contrato nos dois, com peek-lock, devolução, fila de mortas, deduplicação e mensagem agendada
- Emulador oficial como perfil opcional
- **Prova:** o checkout inteiro roda trocando só a configuração do broker

### Fase 18. KYC, Open Banking e Stripe (M) [concluída, ver PROVEDORES.md]
- Onboarding como máquina de estado, com porta de verificação e provedor falso
- Porta de agregação de contas, com adaptador no formato do Plaid e Sandbox opcional
- Adaptador Stripe com assinatura de webhook verificada, modo de teste opcional
- **Prova:** a mesma suíte de contrato passa no simulado e, havendo chave, no sandbox

### Fase 19. Rede de cartão simulada (P) [concluída, ver CARTOES-REDE.md]
- Autorização, compensação, liquidação e estorno como mensagens separadas
- **Prova:** o valor compensado pode diferir do autorizado e o razão continua fechando

### Fase 20. Agentes de IA (M) [concluída, ver AGENTES.md]
- `AGENTS.md`, regras de revisão, varredura de segredos no CI e gancho de pré-commit
- Servidor MCP somente leitura (saldo, extrato, conciliação), com token de escopo restrito e registro de auditoria
- **Prova:** o agente sem escopo é recusado e toda chamada fica no registro

### Fase 21. Entrega e operação (M) [concluída, ver ENTREGA.md]
- Imagens publicadas e implantação num cluster local, com Alertmanager e metas de nível de serviço (SLOs)
- Desenho em Bicep para o Azure, compilado e verificado pelo linter no CI (`make bicep-check`), marcado como não implantado

### Fase 22. Demonstração (P) [concluída, ver DEMO-EN.md]
- Roteiro e demonstração de 10 minutos em inglês
- Matriz Provado, Simulado e Não provado no README

## Front: de estudo para produto

Hoje a interface ensina event sourcing. O produto precisa vender confiança.

**Marca.** Um nome fictício, definido num único arquivo (`brand.ts`), com um nome provisório que você troca quando quiser. Some "Lab", "laboratório" e "estudo" das telas. O texto de cada tela passa a falar com o cliente, não com o aluno.

**Idioma.**
- Português do Brasil e inglês, com seletor no menu e preferência salva. A escolha inicial segue o navegador.
- Mensagens de erro por código, num dicionário por idioma. O front já traduz pelo código de erro do backend, então não depende do texto do servidor.
- Moeda, data, hora e número pelo `Intl`, usando o idioma da pessoa e a moeda do tenant (£, $ e R$).
- O atributo `lang` do documento muda junto, e o axe roda nos dois idiomas.

**Navegação por papel.**
- **Cliente:** Contas, Pagamentos, Depósitos, Cartões e Configurações.
- **Operador:** fila de conciliação, explorador do razão, mensagens mortas e revisão de KYC.
- **Administrador:** tenants, configuração e papéis.
- As telas de ensino (Oficina, Privacidade e Rastros) viram "Por baixo dos panos", visíveis a operadores ou por um interruptor "Mostrar detalhes de engenharia". Isso mantém a demonstração técnica sem sujar o produto.

**Dados de demonstração.** Os três tenants, com clientes e histórico, criados por um script. Quem abre o app vê um banco funcionando, não uma tela vazia.

**Acabamento.** Esqueletos de carregamento, estados vazios com orientação, erros em linguagem de produto e extrato exportável.

## Memória

A máquina tem 8 GB. Keycloak, EventStoreDB, Kafka, Postgres e Mongo juntos não cabem confortavelmente. O compose ganha perfis (`core`, `identity`, `ops`, `observability`) e sobe um grupo por vez. O emulador do Service Bus, que pede SQL e memória própria, fica sempre num perfil à parte.

## O que não dá para provar, e dizemos

- **Nuvem:** sem conta Azure, nada é implantado nem medido.
- **Bancos e provedores reais:** prazos de liquidação, janelas de corte, formatos reais de arquivo e limites de taxa.
- **Regulação:** autenticação forte de cliente (PSD2), regras da FCA e a certificação com as bandeiras de cartão.
- **Escala:** latência, vazão e vários nós. O lab roda com um nó de cada coisa.
- **Precisão de KYC:** verificar documento de verdade exige um provedor real.
