# Pagamento

Serviço responsável pelas versões de orçamento, decisões do cliente, cobranças, tentativas de pagamento e registros de notificações do provedor.

## Regras do orçamento

O orçamento parte da reserva bloqueada de Catálogo e Estoque para a OS e operação informadas. A proposta congela as descrições, quantidades e valores da reserva em reais (BRL).

| Regra do legado | Aplicação em Pagamento |
| --- | --- |
| `Order.CalculateBudget` soma os subtotais de serviços e materiais. | Serviços usam horas × preço por hora. Materiais usam o preço de referência. Cada preço unitário é arredondado para duas casas antes de multiplicar pela quantidade. |
| `OrdersService.ApproveBudget` verifica cadastro ativo e titularidade. | O caso de uso valida ambos antes de decidir a versão vigente por meio de `IOrderCustomerAccess`. |
| `Order.ApproveService` só decide enquanto aguarda aprovação. | Cada versão admite uma decisão. Aprovar, recusar e pedir alterações têm efeitos distintos. Uma nova versão requer a revisão da proposta anterior, quando ela já foi emitida. |

O reenvio de uma emissão com a mesma versão e o mesmo bloqueio recupera a proposta gravada. Repetir a mesma decisão na versão vigente recupera o resultado original.

## Integrações

- `IReservationReader` lê os itens da reserva.
- `IQuoteStore` usa DynamoDB para consultar a última versão ou uma versão específica e gravar a versão ou a decisão junto com o respectivo evento.
- `IPaymentProvider` define criação e consulta de cobranças. O ID local da cobrança serve de referência externa e chave de idempotência na criação.

A integração HTTP, a publicação em SQS e o adaptador do Mercado Pago seguem nas REQ-03 e REQ-04.

## Armazenamento DynamoDB

O Terraform em `terraform/` define cinco tabelas por ambiente. O índice `ChargesByOrder` lista o histórico de cobranças por `order_id` e `created_at`. Grave `created_at` em UTC ISO 8601, com formato e precisão uniformes, para preservar a ordem cronológica. A cobrança vigente vem de `OrderChargeState` pela chave `order_id`.

Cada ambiente usa seu backend. Depois do provisionamento, `terraform -chdir=terraform output -json dynamodb_environment` fornece os nomes das tabelas, do índice e da região para a configuração do workload. No EKS, o workload usa a ServiceAccount `pagamento` no namespace `pagamento` com a associação de Pod Identity da Infraestrutura.

O armazenamento de orçamentos usa as configurações `DynamoDb__Region`, `DynamoDb__QuotesTable` e `DynamoDb__IntegrationEventsTable`. As versões usam `order_id` e `version` numérica. Um registro interno na versão zero controla qual versão pode receber decisões e fica fora das consultas de orçamento.

A emissão e a decisão gravam suas mensagens pendentes na mesma transação do orçamento. Essas mensagens usam chaves `outbox#quote#...` e `record_type: OUTBOX` em `IntegrationEvents`, separadas das chaves de notificações do provedor. O `message_id` persistido é o que deve ser enviado nas publicações e retentativas.

`IPaymentLedger` usa `DynamoDb__ChargesTable`, `DynamoDb__OrderChargeStateTable`, `DynamoDb__PaymentsTable` e `DynamoDb__ChargesByOrderIndex` para cobrança e tentativas. O ponteiro da OS guarda a cobrança inicial para reentregas de `ReservationCompleted` e a cobrança vigente para substituição e quitação. O índice atende à consulta de histórico.

Uma quitação válida registra a tentativa, marca a cobrança vigente como paga e grava `PaymentConfirmed` em `IntegrationEvents` na mesma transação. O crédito de uma cobrança substituída ou uma tentativa adicional fica em `REVIEW_REQUIRED`. A devolução manual guarda uma operação por cobrança e só é admitida quando o crédito excedente e a quitação original pertencem a orders distintas do provedor.

`IntegrationEvents` também registra os avisos do provedor por `event_key`. Uma gravação condicional preserva o primeiro recebimento. O token e o prazo da tentativa controlam a aquisição, a conclusão e a retomada. Quando um aviso altera cobrança ou tentativa, o serviço grava a conclusão ou a falha do aviso na mesma transação dos efeitos financeiros.

## Build e execução local

Com o SDK .NET 10, execute na raiz do repositório.

```bash
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release
dotnet test GerenciamentoMecanicaPagamento.slnx -c Release
dotnet run --project src/GerenciamentoMecanicaPagamento --no-launch-profile -- --urls http://127.0.0.1:8080
```

O host responde em `GET /health/live`. Para rodar a suíte completa, mantenha o Docker disponível. Os testes de persistência sobem um container descartável do DynamoDB Local e verificam as consultas, a revisão, as transações e as decisões concorrentes.
