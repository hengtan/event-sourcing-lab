# Multi-região e recuperação de desastre

Aqui você encontra o desenho de uma região primária e uma secundária sobre o Bicep que já existe, como cada armazenamento seria replicado, as metas de RPO e RTO do razão, o roteiro de failover e o motivo de não aceitar escrita de dinheiro nas duas regiões ao mesmo tempo.

> Nada aqui está **implantado nem provado**. O `deploy/azure/main.bicep` é compilado e verificado pelo linter no CI, mas nunca foi implantado, e ele descreve uma região só. Os números de RPO e RTO são **metas**, não medidas, e nenhum passo do roteiro foi ensaiado.

Versão em inglês: [en/MULTI-REGION-AND-DR.md](en/MULTI-REGION-AND-DR.md).

## De onde partimos

O Bicep de hoje cria, numa região só (o parâmetro `location`), dois Container Apps com entrada interna (Ledger e AgentTools), um Service Bus Standard com um tópico por fluxo, um PostgreSQL Flexível `Standard_B1ms` com backup de 14 dias, `geoRedundantBackup: 'Disabled'` e `highAvailability: { mode: 'Disabled' }`, além de Key Vault, identidade gerenciada e Log Analytics ([ENTREGA.md](ENTREGA.md)). Não há EventStoreDB, Mongo nem Kafka no Azure: o desenho deixa o Ledger apontando para o Postgres e a escolha do armazenamento de eventos em aberto.

No Compose, cada armazenamento roda com um nó só (`EVENTSTORE_CLUSTER_SIZE: "1"`, um Postgres, um Mongo em replica set de um membro, Kafka com fator de replicação 1). Ou seja, hoje não existe nem alta disponibilidade dentro de uma região.

## O desenho: primária e secundária

O mesmo `main.bicep` seria implantado duas vezes, uma por região, com um parâmetro novo de papel (`primary` ou `secondary`). A primária recebe todo o tráfego. A secundária fica de pé com réplicas assíncronas e os serviços em escala mínima, pronta para ser promovida, e uma entrada global (Front Door ou Traffic Manager, fora do Bicep atual) aponta para a região ativa.

Antes de pensar em outra região, a primária precisa sobreviver à perda de uma zona. Isso pede trocar o Postgres para um tier com alta disponibilidade (o Burstable não oferece) com réplica síncrona em outra zona, e rodar o EventStoreDB em cluster de três nós em zonas diferentes. Só assim o RPO dentro da região chega a zero.

| Peça | Dentro da primária | Para a secundária | O que se perde no failover |
|---|---|---|---|
| Postgres (razão, sagas, outbox, inbox, checkout) | Alta disponibilidade com réplica síncrona em outra zona | Réplica de leitura entre regiões, assíncrona, promovida no failover; backup geo-redundante ligado | As transações dos últimos segundos que ainda não tinham replicado |
| EventStoreDB (streams das contas e dos agregados do razão) | Cluster de três nós com quórum | Réplica assíncrona: um nó somente leitura na secundária ou uma cópia por assinatura do `$all` | Os eventos que ainda não tinham replicado; promover exige subir um cluster a partir dessa cópia, e esse passo precisa de ensaio |
| Mongo (projeções, feed, jobs de exportação) | Replica set de três membros | Opcional: um membro com prioridade 0 na secundária, só para encurtar o RTO | As projeções se reconstroem a partir dos streams (`POST /admin/projections/{name}/rebuild`); os jobs de exportação pendentes se perdem e o cliente pede de novo |
| Kafka ou Service Bus | Fator de replicação 3 no Kafka | MirrorMaker 2 para o Kafka; no Azure, a recuperação geográfica do Service Bus exige o tier Premium | Mensagens não espelhadas; o outbox no Postgres republica, e a inbox de cada consumidor descarta o repetido |
| Redis (cache quente, cota por tenant, sessões do BFF) | Uma instância por região | Nada: começa frio | O cache se refaz do Mongo, a cota falha aberta, e as sessões do BFF caem, então o usuário entra de novo |
| Armazenamento de objetos (exportações) | Um bucket | Replicação do bucket, ou nenhuma, já que o arquivo pode ser gerado de novo | Links pré-assinados que estavam valendo |

## Metas de RPO e RTO do razão

| Cenário | RPO (meta) | RTO (meta) | Por quê |
|---|---|---|---|
| Perda de um nó ou de uma zona | Zero | Até 2 minutos | Réplica síncrona no Postgres e quórum no EventStoreDB, com failover automático |
| Perda da região primária | Até 60 segundos | Até 30 minutos | Replicação assíncrona entre regiões e um roteiro manual com conferência do dinheiro antes de abrir a escrita |

A meta dos requisitos não funcionais ([REQUISITOS.md](REQUISITOS.md)) é RPO zero para o razão e os eventos e RTO abaixo de 1 hora. Este desenho cumpre as duas na perda de um nó ou de uma zona, e cumpre o RTO na perda da região. O RPO zero entre regiões, por outro lado, exigiria confirmar cada escrita nas duas regiões antes de responder, o que põe a ida e volta entre regiões em todo débito, e por isso este desenho aceita até 60 segundos nesse cenário e registra a exceção aqui.

Um RPO maior que zero entre regiões significa que um lançamento confirmado ao cliente pode não existir na secundária. A conciliação com o banco (`POST /ops/reconciliations`) e a referência única por tenant são o que permite achar e repor esse lançamento depois, sem duplicar.

## O risco próprio do lab: dois armazenamentos replicando em ritmos diferentes

O razão posta o lançamento no Postgres antes de gravar o evento do agregado no EventStoreDB, justamente para que uma queda no meio deixe dinheiro sem evento, nunca evento sem dinheiro ([LEDGER.md](LEDGER.md)). Só que essa ordem vale dentro de uma região. Na secundária, cada armazenamento chega até onde a sua réplica chegou, e se o EventStoreDB estiver mais adiantado que o Postgres, pode aparecer um evento sem o lançamento que o sustentava, que é exatamente o defeito que a ordem evita.

Por isso o roteiro compara os dois antes de abrir a escrita, e a ferramenta para isso é a conciliação interna do razão (`make reconcile-internal`, descrita em [LEDGER.md](LEDGER.md#conciliação-interna-entre-o-razão-e-os-streams)). Ela classifica cada diferença como `JournalWithoutEvent`, `EventWithoutJournal`, `AmountMismatch` ou `StateMismatch`. O lançamento sem evento cujo passo tem regra de adoção é registrado a partir do razão, e o evento sem lançamento, que é justamente o defeito de um EventStoreDB adiantado, nunca é reposto sozinho: vira item de ops para uma pessoa decidir, porque inventar o lançamento a partir do evento moveria dinheiro sem aprovação. O mesmo cuidado vale entre as sagas no Postgres e os streams das contas, mas ali o problema é menor: uma saga retomada repete o passo com a mesma chave de idempotência, e o Accounts não move o dinheiro duas vezes.

## Roteiro de failover

1. Declarar o incidente e congelar a escrita de dinheiro na entrada global, respondendo 503 com `Retry-After`. Os clientes repetem depois com a mesma `Idempotency-Key`.
2. Confirmar que a primária está mesmo fora, para não ter duas regiões aceitando escrita ao mesmo tempo. Na dúvida, cercar a primária (tirar a rota e revogar o acesso dela aos dados) antes de seguir.
3. Promover a réplica do Postgres na secundária e subir o cluster do EventStoreDB a partir da cópia replicada.
4. Rodar `make reconcile-internal` na secundária e só seguir quando ele sair com 0 ou quando cada item de ops que ele abriu (os eventos sem lançamento acima de tudo) tiver dono e decisão.
5. Conferir o dinheiro por célula: o balancete de cada moeda precisa dar zero, como o `cells checksum` já faz numa migração entre células ([MULTITENANCY.md](MULTITENANCY.md)).
6. Reconstruir as projeções do Mongo a partir dos streams e esperar o atraso zerar.
7. Ligar o relay do outbox e os consumidores na secundária. O que já tinha sido publicado sai de novo e a inbox descarta.
8. Abrir a escrita, primeiro para um tenant de teste, depois para todos, e rodar a conciliação com o banco do período do incidente.
9. Depois, reconstruir a antiga primária como secundária, nunca reaproveitando os dados dela sem comparar.

## Por que não ativo-ativo para dinheiro

Ativo-ativo, aqui, quer dizer as duas regiões aceitando débito na mesma conta. O lab protege o saldo com uma revisão esperada no stream e com a verificação de saldo dentro da transação do razão, e as duas são um compare-and-set num líder só. Com um líder por região e replicação assíncrona entre elas, duas regiões aceitariam, cada uma, um saque do mesmo saldo, e a divergência só apareceria quando a replicação juntasse as duas histórias, com a conta já negativa e o dinheiro já fora.

Tipos que convergem sozinhos (CRDTs) não resolvem, porque a regra "saldo nunca negativo" depende de uma ordem global entre os débitos. Sobram dois caminhos honestos:

- Consenso entre regiões, com um banco que replica de forma síncrona entre três regiões. Funciona, mas cada escrita paga a ida e volta entre regiões.
- Ativo-ativo por tenant: cada tenant tem uma região de casa e escreve só nela, enquanto a outra região atende outros tenants. O lab já tem a peça que falta para isso no razão, o mapa de tenant para célula no catálogo, que poderia ganhar a região. Assim as duas regiões trabalham, mas cada conta continua com um escritor só.

## O que esta página não prova

- Nada foi implantado. O Bicep não tem segunda região, alta disponibilidade, réplica nem backup geo-redundante.
- As metas não foram medidas. Não houve ensaio de failover, e a promoção do EventStoreDB a partir de uma réplica não foi testada.
- A conciliação interna existe e está provada contra EventStoreDB e Postgres reais numa região só, com um crash injetado e um corpus feito à mão ([LEDGER.md](LEDGER.md#o-que-está-provado)). Ela nunca rodou depois de um restore ou de um failover de verdade, com um Postgres atrás do EventStoreDB, e o tempo que ela leva com o histórico inteiro não foi medido, então ainda não entra no RTO.
