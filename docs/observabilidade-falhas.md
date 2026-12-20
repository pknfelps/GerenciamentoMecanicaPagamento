# Falhas, tentativas e compensações — REQ-10-07

[README](../README.md) · [Tarefa no Notion](https://app.notion.com/p/42490f7d0db6811184e3da4619827f29) · [Evidências locais](evidencias/req-10-07.md)

## Contrato dos sinais

O adaptador `OperationSignals` usa o meter/source `Mecanica.Operations`. Seus contadores têm somente `operation`, `outcome` e `operational_state`, todos validados contra listas fechadas. Serviço, versão e ambiente pertencem ao recurso OpenTelemetry. Identificadores não são dimensões nem exemplares de métricas.

| Contador | O que mede |
| --- | --- |
| `mecanica.operations.events` | Um resultado observado da operação |
| `mecanica.operations.technical_failures` | Resultados `technical_failure`, `retry_scheduled` ou `failed` |
| `mecanica.operations.terminal_failures` | Entrada confirmada em `FAILED` de `outbox.publish` ou `webhook.process` |

Os contadores não representam o estoque atual de registros. A condição de alerta futura deve usar a soma dos incrementos de `terminal_failures`, por serviço/ambiente/operação, e não somar os três contadores. A gravação de negócio é a fonte de verdade: perda de telemetria, encerramento do processo após commit e indisponibilidade do Collector podem perder uma amostra. Ausência de amostras não comprova saúde. Não há entrega exatamente uma vez entre banco e plataforma de observabilidade.

| Resultado | Interpretação |
| --- | --- |
| `succeeded` | Operação confirmada na primeira tentativa observada |
| `recovered` | Confirmação após mais de uma tentativa |
| `retry_scheduled` | Nova tentativa permanece prevista pelo fluxo existente |
| `failed` | Registro chegou a `FAILED` |
| `lease_lost` | Tentativa não conseguiu confirmar sua escrita condicional |
| `technical_failure` | Falha técnica da operação, sem afirmar `FAILED` persistido |
| `compensation_requested` | Pagamento confirmou o encerramento da emissão e a outbox da compensação |
| `compensated` | Catálogo confirmou a compensação, ou OS aplicou sua confirmação |
| `business_rejected` | Resultado de negócio, sem incrementar falha técnica |
| `resumed` | Operador retomou o mesmo registro falho |

`operational_state` admite `none`, `PENDING`, `PUBLISHED`, `FAILED` e `PROCESSED`. A contagem de tentativas é um campo positivo de log/trace, não dimensão. Em Pagamento, `notification_key` preserva somente as formas técnicas conhecidas `mercado-pago:event:<id numérico>` ou a chave de order com ID `ORD...`, ação conhecida e versão numérica. Isso permite identificar falha anterior ao vínculo da cobrança sem registrar headers ou entrada arbitrária; o campo fica restrito a logs/traces. Essa extensão de correlação é própria da cópia de Pagamento, mantendo o mesmo contrato de métricas dos demais serviços. Os identificadores `order_id`, `message_id`, `operation_id`, `quote_version` e `charge_id` são preservados quando conhecidos. O span interno tem nome fixo `operation result`; os logs estruturados usam evento 2070 e texto fixo. Não são registrados headers, assinaturas, credenciais, destinatários, corpos de e-mail, resposta do provedor, payloads ou SQL.

## Persistência e idempotência

PostgreSQL emite o resultado da outbox somente depois de `CommitAsync`. Pagamento emite após a escrita condicional DynamoDB ou a transação financeira confirmada. A quinta lease expirada também é observada quando sua escrita de `FAILED` vence. Escrita perdida, consulta repetida e replay não produzem outra falha definitiva. Cada retomada pode iniciar um novo ciclo que, se falhar de novo, produz uma nova entrada em `FAILED`.

Em Pagamento, os comandos operacionais inicializam os providers do SDK sem iniciar o host HTTP ou workers e dividem até três segundos de flush entre os sinais antes de sair. A exportação continua condicionada à configuração de telemetria do ambiente.

Uma publicação recuperada automaticamente usa `attempt > 1`. Retomar a outbox zera o contador do ciclo; o operador observa `resumed` e depois a confirmação pelo mesmo `message_id`. No webhook, o contador total é preservado pela retomada, e o processamento confirmado é `recovered`. O número da tentativa no lease do processador é apenas metadado de observação; não muda a autorização da escrita nem o token de exclusão.

Em compensação, Pagamento registra `compensation_requested` uma vez após a transação que encerra a solicitação e inclui a mensagem na outbox. Catálogo registra `compensated` uma vez após o commit da operação de reserva, inclusive quando confirma ausência reconciliada. OS registra `compensated` uma vez após a transição confirmada no histórico. São etapas diferentes; não somar suas contagens como se representassem compensações distintas. Replay e conflito não contam como novo sucesso. Falha de commit não declara efeito compensado.

A recusa do orçamento pelo cliente produz `order.transition / business_rejected` e permanece identificável também pelo motivo `BudgetRejected` do histórico. Seu span termina como `Ok`, sem falha técnica. A recusa de uma requisição pelo Mercado Pago é uma falha da integração e não representa a decisão do cliente sobre o orçamento.

## Integrações e e-mail

Mercado Pago identifica `mercado_pago.create`, `.read`, `.cancel` e `.refund`. O adaptador registra sucesso ou falha técnica, sem conteúdo/headers do provedor. Cancelamento solicitado pelo chamador continua preservado e não é contado como falha do provedor. A retentativa e a recuperação do processamento ficam no sinal de `webhook.process` ou da operação responsável.

E-mail identifica `email.send`. No SQS, `ApproximateReceiveCount` válido distingue primeira captura e entrega recuperada. Falha mantém a resposta parcial para nova entrega. Mesmo na quinta recepção, a função não inventa estado `FAILED`: o esgotamento de entrega é observado na DLQ nativa, cuja coleta/alerta pertencem às REQs 10-08/10-10. A entrega de e-mail permanece ao menos uma vez; esses sinais não introduzem deduplicação de SMTP.

O SDK de e-mail só é ativado com `Telemetry__Enabled=true` e endpoint OTLP HTTP/protobuf configurado. Usa recurso `mecanica-email`, views fechadas, exemplares desligados, buffers limitados e timeout de 100 ms; o flush divide até 500 ms entre sinais, preservando 500 ms para resposta. A falha de observação não muda a resposta SMTP. Após autorização explícita do usuário para Hom, o SAM habilita o SDK e a camada fixada somente em `hom`. A saída TCP443 pela NAT e as permissões de leitura do segredo New Relic e de consulta da camada também são exclusivas de Hom. Em Prd, a camada é removida por `AWS::NoValue`, a telemetria fica desativada e não há novos acessos de rede ou segredo. O workflow verifica a camada de Auth e do e-mail Hom; testes offline conferem a resolução das duas formas de artefato. Nenhum deploy ou Terraform apply foi executado; a ingestão real será validada na próxima subida de Hom.

## Consultas para a próxima etapa

Exemplos de NRQL a conferir em Hom quando os sinais estiverem ingeridos, sem criar dashboards ou alertas nesta tarefa:

```sql
FROM Metric SELECT sum(mecanica.operations.terminal_failures)
WHERE deployment.environment.name = 'hom'
FACET service.name, operation, operational_state TIMESERIES
```

```sql
FROM Metric SELECT sum(mecanica.operations.events)
WHERE deployment.environment.name = 'hom'
AND outcome IN ('recovered', 'compensated', 'compensation_requested')
FACET service.name, operation, outcome TIMESERIES
```

Para investigar um caso, filtrar logs/spans por `order_id`/`message_id` e cruzar com `operation`, `outcome`, `operational_state` e `attempt`. O recebimento W3C e os links de processamento de mensagens continuam na REQ-10-04. O receptor OTLP local comprova a emissão; não comprova ingestão New Relic, limiares de alerta ou aceites da próxima subida de Hom.
