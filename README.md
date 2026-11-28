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
- `IQuoteStore` define a gravação condicional da versão e da decisão com os respectivos eventos.
- `IPaymentProvider` define criação e consulta de cobranças. O ID local da cobrança serve de referência externa e chave de idempotência na criação.

Os adaptadores DynamoDB, HTTP, SQS e Mercado Pago seguem nas REQ-02, REQ-03 e REQ-04.

## Armazenamento DynamoDB

O Terraform em `terraform/` define cinco tabelas por ambiente. O índice `ChargesByOrder` lista o histórico de cobranças por `order_id` e `created_at`. Grave `created_at` em UTC ISO 8601, com formato e precisão uniformes, para preservar a ordem cronológica. A cobrança vigente vem de `OrderChargeState` pela chave `order_id`.

Cada ambiente usa seu backend. Depois do provisionamento, `terraform -chdir=terraform output -json dynamodb_environment` fornece os nomes das tabelas, do índice e da região para a configuração do workload. No EKS, o workload usa a ServiceAccount `pagamento` no namespace `pagamento` com a associação de Pod Identity da Infraestrutura.

## Build e execução local

Com o SDK .NET 10, execute na raiz do repositório.

```bash
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release
dotnet test GerenciamentoMecanicaPagamento.slnx -c Release
dotnet run --project src/GerenciamentoMecanicaPagamento --no-launch-profile -- --urls http://127.0.0.1:8080
```

O host responde em `GET /health/live`. Os testes exercitam os casos de uso de orçamento com substitutos das integrações e verificam cálculo, acesso, revisão e decisões concorrentes.
