<img src="../assets/icons/cqrs.svg" width="56" align="right" alt="">

# Perguntas de entrevista, respondidas com o que foi construído

Cada resposta aponta para código e teste deste repositório. Onde o lab não resolve algo, a resposta diz.

## Event sourcing

**1. Por que não guardar o saldo numa coluna?**
Porque o saldo é uma consequência, e o que importa é o que aconteceu. Guardar os eventos dá auditoria completa, replay e consulta no tempo (`GET /accounts/{id}/balance-at`) sem custo extra. O preço é que toda leitura precisa de uma projeção ou de um replay.
*No código:* `Account` em `Lab.Accounts.Domain`. *Teste:* o replay do `account-123` fecha em 5.650.

**2. Como você evita dois saques simultâneos estourarem o saldo?**
Concorrência otimista. O append no stream diz qual revisão espera. Se outro escritor chegou antes, o append falha, o `AggregateExecutor` recarrega, decide de novo e tenta, até 5 vezes. Não há lock.
*Teste:* quatro saques simultâneos numa conta de 100 deixam exatamente três passarem, contra o EventStoreDB real.

**3. O stream cresce para sempre. E a performance de carregar um agregado?**
Snapshot: a cada N eventos grava-se o estado num stream irmão (`snapshot-account-...`) e o carregamento parte dele. Só carrega o resto. O snapshot é cache, nunca fonte de verdade: apagado, tudo continua certo.
*No código:* `SnapshottingRepository`.

**4. O formato de um evento precisa mudar. O que acontece com os antigos?**
Nada. Eles ficam como foram gravados. Um upcaster sobe o payload para a versão atual a cada leitura. A cadeia é validada ao subir o serviço: ciclo, duas saídas da mesma versão ou ponta sem classe impedem a partida.
*Teste:* grava um `v1` cru direto no EventStoreDB, lê como `v2` e confere que os bytes guardados continuam intactos. *Detalhe:* [HARDENING](HARDENING.md).

**5. O contrato externo muda junto com o evento interno?**
Não deve. O evento interno virou `v2`, mas o publicado no Kafka continua `account.money-deposited.v1`. O que é interno evolui livremente, o que é publicado é compromisso com terceiros.

## CQRS e projeções

**6. A leitura está atrás da escrita. Como o usuário não vê saldo velho?**
Duas leituras com garantias diferentes. `/ledger` vem do event store e reflete a escrita na hora. `/accounts/{id}` e `/statement` vêm da projeção no Mongo e aceitam atraso. A resposta do próprio `POST` já vem do event store, então quem escreve sempre vê o que escreveu.

**7. A projeção quebrou no meio. Como não perder nem duplicar?**
A projeção grava o dado e o checkpoint na mesma transação do Mongo. Se cair, retoma do último checkpoint e reaplica de forma idempotente. É o segundo dos três pontos de dual write do lab.
*Teste:* apaga o Mongo inteiro e reconstrói pelo replay.

## Saga

**8. Orquestração ou coreografia?**
Depende de quanto a história precisa ser enxergada num lugar só. A transferência é orquestrada: um fluxo curto, com compensação que precisa ser auditável. O checkout é coreografado: seis serviços que reagem a eventos, sem ninguém coordenando. O lab implementa os dois para a comparação ser feita com evidência. O custo da coreografia aparece no [documento do checkout](SAGA-CHECKOUT.md): o fluxo não está escrito em lugar nenhum, está espalhado.

**9. Como a compensação funciona se o evento não pode ser apagado?**
Compensar é escrever um fato novo. O débito de 100 vira um crédito de 100 com a referência do estorno. O histórico mostra os dois.
*Veja:* `make demo`, bloco 2: `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`.

**10. Compensable, pivot e retryable?**
Os passos antes do pivot podem ser desfeitos. O pivot é o ponto sem volta, depois dele a saga só avança. Os passos depois do pivot nunca são compensados: repetem com retry até dar certo ou a saga vai para `NeedsAttention` para um humano. A definição da saga recusa uma ordem que viole isso.

**11. O orquestrador caiu no meio. E agora?**
O estado da saga é gravado a cada transição, com versão otimista. Quem sobe depois lista as sagas abertas e continua de onde parou. Não existe caminho de recuperação separado. Os passos precisam ser idempotentes, porque uma queda entre executar e gravar repete o passo.
*Teste:* mata o serviço no meio e confere que o débito aconteceu uma vez só.

## Dual write e outbox

**12. O que é dual write e por que é perigoso?**
Gravar no banco e publicar no Kafka sem uma transação que cubra os dois. Se cair entre as duas, ou perde a mensagem (gravou, não publicou) ou publica um fantasma (publicou, não gravou). O lab reproduz os dois defeitos em testes antes de consertar.
*Teste:* `DualWriteTests`.

**13. Como o outbox resolve?**
Grava o dado e a mensagem na mesma transação. Um relay, ou o Debezium lendo o WAL, publica depois. A entrega passa a ser *pelo menos uma vez*. O outbox recusa escrever fora de uma transação, o que impede o erro de voltar sem querer.

**14. E se o relay publicar duas vezes?**
O consumidor é idempotente. A inbox registra o id da mensagem na mesma transação do efeito: ou os dois acontecem, ou nenhum.
*Teste:* queda entre publicar e marcar, a mensagem volta e o efeito é aplicado uma vez só.

**15. No Accounts não há tabela de outbox. Por quê?**
Porque o event store já é um log durável e ordenado. Uma subscription publica no Kafka e só depois move o checkpoint. Se cair, reenvia, e o id estável do evento deduplica no destino. Uma única escrita, então não há dual write.

## Idempotência

**16. Como funciona a Idempotency-Key?**
Em três camadas. Na borda, o header, guardado com o hash do corpo: a mesma chave repete o resultado, a mesma chave com outro corpo é `422`, e a chave ainda em processamento é `409`. No domínio, a `reference` dentro do agregado. No consumidor, o id do evento na inbox.

## Operação e hardening

**17. LGPD num log imutável?**
Crypto-shredding. O dado pessoal nunca entra em claro: é cifrado com uma chave por cliente. Apagar o cliente é apagar a chave, e o texto cifrado, na tabela, no outbox e no tópico, vira lixo.
*Teste:* depois do `DELETE`, o tópico lido do início não contém o e-mail e a API devolve `[erased]`.
*Limites honestos:* um backup do banco de chaves restaurado traz tudo de volta, e não há rotação da chave mestra.

**18. Como você acha um erro que passou por seis serviços?**
Um correlation id nasce na borda e acompanha tudo: evento no event store, coluna do outbox, header do Kafka, contexto do consumidor, estado da saga e chamada HTTP seguinte. Fica em `AsyncLocal`, então ninguém repassa à mão.
*Limite:* não é tracing distribuído. Não há spans nem tempo por salto. O passo seguinte é trocar por OpenTelemetry.

**19. Como você impede a arquitetura de degradar?**
Testes de arquitetura quebram o build. Domain não conhece Infrastructure, os building blocks não conhecem serviço, contratos não dependem de nada nosso. A regra deixa de ser combinado e vira falha de CI.

## Trade-offs

**20. Quando você NÃO usaria event sourcing?**
Quando o domínio é um CRUD sem valor no histórico, quando a equipe não aceita consistência eventual, ou quando consultas ad hoc dominam. Event sourcing cobra: versionamento de evento, projeções, replay, e mais gente entendendo o modelo. Em contas, pedidos e tudo o que tem auditoria como requisito, esse custo se paga.

**21. O que este lab não cobre?**
Vários nós e balanceamento, medição de latência e vazão, rotação de chaves, OpenTelemetry, e o Debezium por teste automatizado. Está tudo declarado no [roadmap](ROADMAP.md) e nos limites de cada documento.
