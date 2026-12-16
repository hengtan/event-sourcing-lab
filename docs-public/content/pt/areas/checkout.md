---
title: Checkout
lead: Pedidos, estoque, pagamento, nota fiscal, notificação e antifraude, coordenados por eventos no Kafka.
sources:
  - docs/en/SAGA-CHECKOUT.md
  - docs/MENSAGERIA.md
  - docs/en/MULTITENANCY.md
  - src/Services/Checkout
  - docs/en/KEDA-SCALING.md
  - deploy/k8s/scaling/scaledobjects.yaml
---
## Fundamentos

Seis serviços reagem aos eventos uns dos outros, sem que nenhum precise chamar outro para fechar um pedido. Cada serviço tem o próprio banco e grava a sua linha e a linha do outbox na mesma transação.

## Guia de implementação

O fluxo começa com um pedido. A partir daí, os consumidores processam cada mensagem uma única vez graças à caixa de entrada, mesmo quando o relay entrega a mesma mensagem duas vezes.

Toda mensagem de um pedido leva o id do pedido como chave, por isso cai numa partição só e chega a cada consumidor na ordem em que foi gravada. Isso continua valendo quando instâncias de um consumidor entram, saem ou caem: um teste de mensageria com a mesma montagem de outbox, relay e inbox mata um membro no meio de um backlog e, mesmo assim, cada efeito é aplicado uma vez e na ordem, já que o novo dono recomeça do último offset confirmado e a caixa de entrada recusa o que já foi aplicado.

@operations

## Eventos

Os passos se dividem pelo que dá para desfazer. Criar o pedido e reservar o estoque são passos compensáveis. O pagamento é o pivô: depois que ele é aprovado, o fluxo só anda para a frente. Já a nota fiscal e a notificação podem ser repetidas até dar certo.

Quando um pagamento é recusado, o serviço publica `payment.declined` e o Estoque devolve as unidades reservadas.

## Erros e solução de problemas

Uma mensagem que continua falhando vai para uma fila de mensagens mortas, em vez de travar o tópico. Para investigar, um trace e um id de correlação acompanham o pedido pelos seis serviços.

Se o Kafka cair, os pedidos continuam entrando com 202, porque cada um vai para o Postgres junto com o seu evento, e o outbox guarda os eventos até o broker voltar. Um teste de caos mata o contêiner do Kafka por 60 segundos enquanto chega um pedido a cada 250 ms, e outro congela uma segunda instância de Payments com SIGSTOP no meio de uma cobrança, até o grupo entregar as partições dela à instância saudável. Nos dois casos, todo pedido termina concluído, chega ao gateway de pagamento exatamente uma vez e todo outbox esvazia, já que o gateway é chamado dentro da transação da caixa de entrada e uma segunda entrega da mesma mensagem espera a primeira ou a encontra pronta. Com o broker fora do ar, o alerta de atraso fica mudo e só os alertas do outbox podem avisar, mas eles esperam uns 2 minutos antes disso. Por isso uma queda curta como a do ensaio, em que o broker voltou a responder 76 segundos depois do `kill`, não levanta alerta nenhum, e um teste trava esse comportamento; outro teste, com uma queda de vários minutos, mostra os dois alertas do outbox disparando e se resolvendo quando o outbox esvazia.

## Escopo e limites

Seguir um pedido por seis bancos e seis tópicos é bem mais trabalhoso do que ler uma tabela de saga, e é por causa desse custo que Transferências usa orquestração. Pedidos e Checkout são isolados pelo dono do cliente, mas ainda não por tenant.

No k3s local, o KEDA escala os consumidores do antifraude e da nota fiscal pelo atraso do grupo, de 1 até 6 réplicas, que é o número de partições do tópico que cada um lê: um sétimo consumidor ficaria sem partição. Com um backlog de 150.000 pedidos, o antifraude chegou a 6 réplicas em 27 segundos, esvaziou a fila pouco mais de duas vezes mais rápido que com uma, voltou a 1 réplica 85 segundos depois de a fila zerar e gravou exatamente uma marcação de fraude por pedido. Essa execução foi num nó só, dividido com outras cargas, só o antifraude recebeu backlog, e a demo e o Compose continuam com uma réplica de cada consumidor.
