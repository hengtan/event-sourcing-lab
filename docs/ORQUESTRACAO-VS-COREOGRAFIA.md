<img src="../assets/icons/orchestrator.svg" width="56" align="right" alt="">

# Orquestração e coreografia, medidas no mesmo laboratório

Os dois estilos existem aqui, rodando. A **transferência** é orquestrada (`Lab.Transfers.Host`, um serviço que dirige a saga). O **checkout** é coreografado (seis serviços que só trocam eventos). Cada afirmação abaixo aponta para o teste que a sustenta.

## Lado a lado

| Pergunta | Orquestração (transferência) | Coreografia (checkout) |
|----------|------------------------------|------------------------|
| **Onde está o fluxo?** | Em um lugar: `TransferSaga.Define`, três passos em ordem. | Em lugar nenhum. Está espalhado em seis conjuntos de consumers. Só [SAGA-CHECKOUT.md](SAGA-CHECKOUT.md) e os testes o descrevem. |
| **Em que passo está?** | `GET /transfers/{id}` devolve status, motivo da falha e o histórico completo. Uma chamada. | É preciso perguntar a Orders, Payments, Invoices e Notifications. O teste `Happy_flow_...` faz exatamente quatro consultas. |
| **Quem conhece quem?** | O orquestrador conhece a API do Accounts (`HttpAccountsGateway`). O Accounts não sabe que o Transfers existe. Acoplamento em uma direção. | Ninguém conhece ninguém. Só o contrato de evento é compartilhado. |
| **Adicionar um passo** | Editar a definição da saga, em um arquivo. | Criar um consumer novo, sem tocar nos outros. O Antifraude entrou assim (`Antifraud_joins_late_...`). |
| **Ponto único de falha** | O serviço Transfers. Se cair, nenhuma transferência avança. | Não há um driver central. A dependência compartilhada é o Kafka. |
| **Queda no meio** | A saga está no Postgres. Ao subir, o runner continua do último passo. Teste `Killing_the_service_mid_saga_...`: o débito acontece uma vez. | Cada consumer commita inbox, efeito e eventos juntos. A mensagem volta e é reprocessada sem duplicar (`Retrying_the_request_...`). |
| **Compensação** | Uma ordem central e explícita: o cursor desfaz do último passo para o primeiro. Teste `A_missing_destination_...`: o extrato mostra o `transfer-out` e o reembolso. | Cada serviço reage sozinho ao evento de falha. `payment.declined` é consumido por Orders **e** Inventory, sem ordem entre eles. |
| **Retry** | Uma política central (`SagaRetryPolicy`) por passo. | Um retry por consumer, mais tópico dead letter. |
| **Depurar** | Histórico e estado em uma tabela. | Seguir um pedido por seis bancos e seis tópicos. É o custo que o vídeo aponta. A Fase 6 acrescenta um correlation id. |

## O que a orquestração custa de verdade

- **O orquestrador vira dono do conhecimento.** Ele sabe que depois do débito vem o crédito e o que desfazer. Se esse conhecimento crescer sem disciplina, vira o serviço-deus do slide.
- **Acoplamento ao protocolo do outro lado.** A `HttpAccountsGateway` traduz recusa de negócio (422, 404) em falha de passo e erro de infraestrutura (5xx) em exceção para retry. Errar essa fronteira faz a saga reembolsar dinheiro que nunca saiu. Por isso ela é a única classe que sabe como o Accounts responde.
- **Um processo a mais para operar** e para manter de pé.

## O que a coreografia custa de verdade

- **O fluxo é implícito.** Quem lê um serviço não vê o processo. Quem muda um evento quebra consumidores que não sabe que existem.
- **Compensação sem coordenação.** Funciona porque cada compensação é independente (devolver estoque não depende de cancelar o pedido). Se uma dependesse da outra, a coreografia não bastaria.
- **Consistência só eventual**, visível para o cliente: o `POST /orders` devolve `Pending`.

## Como escolher

| Se... | Prefira |
|-------|---------|
| O processo tem ordem rígida, poucos passos e compensação encadeada (dinheiro saindo de uma conta e entrando em outra) | **Orquestração** |
| Você precisa responder "onde está esta operação?" para o cliente ou para o suporte | **Orquestração** |
| Muitas equipes, muitos reagentes ao mesmo fato, e serviços novos entrando sempre | **Coreografia** |
| Cada reação é independente e pode falhar sem afetar as outras | **Coreografia** |
| O fluxo cresceu e ninguém consegue desenhá-lo de memória | Reavaliar: provavelmente já pede um orquestrador ou, ao menos, um mapa vivo |

Os dois podem conviver, como aqui: o checkout poderia disparar uma transferência orquestrada para estornar um pagamento sem que nenhum dos dois estilos precise saber do outro.

## O que NÃO foi medido

Não há benchmark de latência nem de vazão. O runner da orquestração faz polling a cada 250 ms quando está ocioso, o que adiciona latência que a coreografia, guiada por eventos, não tem. Qualquer comparação de desempenho exigiria medir, e este laboratório mede correção, não velocidade.
