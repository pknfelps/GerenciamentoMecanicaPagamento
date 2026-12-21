# Espera pela decisão do orçamento — REQ-10-06

[README](../README.md) · [Observabilidade](observabilidade.md) · [Métricas](../src/GerenciamentoMecanicaPagamento/Infrastructure/Observability/QuoteWaitTelemetry.cs) · [Leitura DynamoDB](../src/GerenciamentoMecanicaPagamento/Infrastructure/DynamoDb/DynamoDbQuoteWaitReader.cs) · [Testes](../tests/GerenciamentoMecanicaPagamento.Tests/QuoteWaitMetricsTests.cs) · [Evidências](evidencias/req-10-06.md) · [Notion](https://app.notion.com/p/42490f7d0db681e19735fc1e4ae41699)

## Fonte e semântica

Cada versão de orçamento é identificada por order_id/version. issued_at é o instante persistido de emissão. O decided_at lógico corresponde ao campo já existente decision.recorded_at, persistido junto da decisão e de sua mensagem na transação DynamoDB; nenhum contrato HTTP/SQS ou campo financeiro foi renomeado.

AWAITING_DECISION contribui para volume e idade. Após uma decisão confirmada, sua duração é a diferença entre esses instantes daquela versão, por resultado approved/rejected/changes_requested. O adaptador observa somente TryDecideAsync confirmado; condição perdida, rollback e repetição idempotente não repetem a medição. O candidato usado na gravação contém issued_at da versão lida e o RecordedAt que a transação confirmou. O tempo posterior de outbox, recusa/reabertura de reserva ou processamento da OS não estende a espera do cliente.

Uma nova versão, após pedido de alteração, começa outro intervalo a partir de seu próprio issued_at. A versão zero de guarda não é orçamento e não integra o índice. Zero real até a decisão é válido; uma decisão com relógio anterior à emissão não gera zero artificial nem modifica o resultado de negócio já confirmado: a amostra é descartada e a falha de observação é sinalizada.

## Instrumentos

Meter `Mecanica.Quotes`, recurso service.name=mecanica-pagamento e ambiente/versão/Pod da REQ-10-02.

| Instrumento | Tipo/unidade | Semântica |
| --- | --- | --- |
| `mecanica.quotes.awaiting.count` | ObservableGauge / `{quote}` | Quantidade de versões abertas na última coleta utilizável. |
| `mecanica.quotes.awaiting.oldest.age` | ObservableGauge / `s` | Agora menos o menor issued_at das versões abertas dessa coleta. |
| `mecanica.quotes.awaiting.snapshot.age` | ObservableGauge / `s` | Idade da última coleta concluída; permite identificar dados desatualizados. |
| `mecanica.quotes.decision.wait.duration` | Histogram / `s` | issued_at → decision.recorded_at por outcome=approved/rejected/changes_requested. |
| `mecanica.quotes.telemetry.failures` | Counter / `{failure}` | Falha local de observação; operation=collect_waiting/record_decision, outcome=failure. |

Antes da primeira coleta não há pontos de volume/idade. Uma coleta válida sem versões abertas emite count=0 e oldest.age=0: nesse instrumento, zero indica ausência de espera, não uma duração de decisão. Em falha, o último snapshot válido é mantido; após 90 s de idade seus pontos de volume/idade são suprimidos, enquanto snapshot.age continua mostrando a defasagem. Relógio anterior ao snapshot suprime as idades negativas. Quando os gauges não têm observador, não ocorre leitura do banco.

As callbacks de gauges leem apenas o snapshot imutável em memória e o relógio. Não fazem I/O. O [contrato de instrumentos observáveis do .NET](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/metrics-instrumentation) recomenda callbacks rápidas; a coleta ocorre no hosted service separado, na inicialização e com espera de 30 s entre rodadas, com orçamento de 3 s para a rodada completa. Cancelamento/erro não publica agregados parciais.

Os gauges representam o conjunto global de versões do serviço, e cada réplica pode observar esse mesmo conjunto. Consultar latest e a idade da coleta; não somar os gauges entre réplicas. A coleta não é um inventário global transacional. Ausência de ponto/host e dados desatualizados não comprovam que não existem orçamentos aguardando.

## Índice e acesso

O Terraform de Pagamento acrescenta `QuoteDecisionWait` na tabela quotes: awaiting_partition (HASH) e issued_at (RANGE), projeção KEYS_ONLY. A emissão grava awaiting_partition=AWAITING_DECISION no mesmo Put transacional da versão; a decisão remove o atributo no mesmo Update que confirma estado/horário/outbox. A presença desse atributo torna o índice [esparso](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/bp-indexes-general-sparse-indexes.html).

O leitor percorre Query paginada (100 candidatas por página) e confere cada versão com GetItem consistente na tabela principal, projetando apenas status/issued_at/decision.recorded_at. Essa conferência descarta versões já decididas ainda visíveis no índice. Não lê itens, descrições, contato ou comentário para a coleta. A [consistência dos GSIs é eventual](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/HowItWorks.ReadConsistency.html): uma versão recém-emitida pode aparecer somente em uma rodada posterior. A conferência da tabela reduz candidatos encerrados, mas não torna a enumeração global uma fotografia atômica.

Infraestrutura acrescenta somente dynamodb:Query ao ARN exato de QuoteDecisionWait na tabela de Pagamento do próprio ambiente. GetItem da tabela já era permitido. Não se concedeu Scan, BatchGet, acesso a outro serviço/ambiente ou ação curinga ao runtime. Os testes Terraform conferem as chaves/projeção e o isolamento Hom/Prd sem acesso AWS.

Na próxima recriação limpa, aplicar Infraestrutura com a permissão e o Terraform de Pagamento com o índice antes de publicar o workload correspondente. Hom continua descartado; nenhum recurso foi provisionado nesta tarefa. Não há backfill de versões antigas sem awaiting_partition; o projeto adota dados limpos na próxima subida.

## Logs, traces e limites

Decisão confirmada: evento técnico 2060 e span Internal `quote decision`, fonte Mecanica.Quotes, sujeito à amostragem. Identificadores order_id/quote_version/operation_id e outcome/wait_seconds são preservados; o log inclui issued_at/decided_at em UTC. Falha de observação: evento 2061/operation, sem mensagem bruta da exceção. Comentário, descrição, cliente, preço, corpo, headers, baggage e tracestate não são exportados por essa instrumentação.

Views permitem somente outcome/operation nas métricas e aplicam a configuração adequada a Gauge/Counter/Histogram. IDs de caso ficam nos logs/traces; exemplares continuam desabilitados. A sanitização de Pagamento é uma extensão da versão do proprietário; as cópias dos demais serviços não foram alteradas.

Medições de decisão são de melhor esforço, sem outbox/replay/backfill de telemetria. Uma interrupção entre commit e emissão pode perder amostra. Isso não muda a decisão durável nem cria uma garantia de entrega única no backend. Os gauges são refeitos a partir do banco após reinício/coleta; a idade da última coleta permite avaliar sua atualidade.

## Consultas de exemplo

O [request Query](consultas/req-10-06-wait-query.json) mostra a enumeração de candidatas. Repetir com ExclusiveStartKey=LastEvaluatedKey até o cursor ficar vazio e conferir o estado base como faz o leitor; uma única página não representa o total. O JSON é referência de formato, sem credenciais, e não é apresentado como captura de uma chamada AWS.

NRQL preparado para a próxima subida, sem execução em New Relic nesta rodada:

```sql
SELECT latest(`mecanica.quotes.awaiting.count`) AS 'Versões aguardando',
       latest(`mecanica.quotes.awaiting.oldest.age`) AS 'Idade mais antiga (s)',
       latest(`mecanica.quotes.awaiting.snapshot.age`) AS 'Defasagem da coleta (s)'
FROM Metric WHERE `service.name` = 'mecanica-pagamento' AND `deployment.environment.name` = 'hom'
SINCE 5 minutes ago
```

Interpretar a contagem/idade somente com coleta recente e serviço disponível. O NRQL latest pode continuar mostrando um ponto histórico após a emissão ter sido suprimida; a consulta de defasagem/disponibilidade não é opcional para esse diagnóstico.

```sql
SELECT average(`mecanica.quotes.decision.wait.duration`) AS 'Espera média (s)',
       count(`mecanica.quotes.decision.wait.duration`) AS 'Decisões medidas'
FROM Metric WHERE `service.name` = 'mecanica-pagamento' AND `deployment.environment.name` = 'hom'
FACET outcome SINCE 1 hour ago
```

```sql
SELECT issued_at, decided_at, wait_seconds, outcome, operation_id, `trace.id`, `span.id`
FROM Log WHERE `service.name` = 'mecanica-pagamento' AND `deployment.environment.name` = 'hom'
AND order_id = 'SUBSTITUIR_PELO_UUID_TECNICO' AND quote_version = 10
SINCE 1 hour ago LIMIT 100
```

## Verificação local

Docker/Linux ativo. A solução completa de Pagamento exige o manifesto SQS com e-mail de Infraestrutura e perfis SagaIntegration/BddMercadoPago; ver os comandos e contadores nas evidências. QUOTE_WAIT_EVIDENCE_DIRECTORY opcional indica uma pasta absoluta onde os testes gravam medições efetivamente observadas com dados sintéticos.

As fixtures e `local/verify.py` criam as mesmas cinco tabelas/quatro índices. O roteiro local valida a projeção do índice e a consulta financeira HTTP com referências HTTPS simuladas; força telemetria desligada e remove overrides OTLP herdados, preservando seu escopo loopback. Os testes específicos fazem a coleta de gauges e decisões com DynamoDB Local e o envio OTLP real a receptor local. A suíte Python de Infraestrutura também verifica os Collectors reais; isso não substitui o aceite de rede/identidade/ingestão em Hom das REQs 10-01/09/11.
