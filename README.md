# Pagamento

Serviço responsável pelas versões de orçamento, decisões do cliente, cobranças, tentativas de pagamento e registros de notificações do provedor.

## Topologia e propriedade

[Visão geral da arquitetura](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/docs/arquitetura/README.md) · [Topologia e propriedade](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/docs/arquitetura/topologia.md) · [Integrações HTTP/SQS](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/docs/arquitetura/integracoes.md) · [Guia de SQS local e resultados](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/local/saga/README.md).

Este repositório mantém o workload de `pagamento`, cinco tabelas DynamoDB, índices `ChargesByOrder`, `OutboxWork` e `NotificationWork`, entrada SQS e DLQ. Não usa PostgreSQL. Infraestrutura mantém cluster, namespace, Pod Identity, referências de permissões e ingresso; o serviço opera sua imagem, dados e consumidores.

## Participação na Saga

Pagamento emite a versão a partir da reserva bloqueada e publica a emissão e a decisão do cliente. A cobrança começa após `ReservationCompleted`. O crédito verificado gera `PaymentConfirmed`, e o encerramento de uma emissão inviável gera `CompensateQuote`.

[Coreografia e diagramas](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/docs/arquitetura/saga.md) · [Contratos SQS](contracts/sqs/README.md) · [Perfil local da Saga](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/local/saga/README.md)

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

O adaptador do Mercado Pago segue na REQ-04.

## Processamento das notificações

O índice esparso `NotificationWork` lista os avisos prontos ou com tentativa expirada. Cada ciclo permite até cinco tentativas. Falhas recuperáveis são reagendadas em 1, 2, 4 e 8 segundos. Para retomar um registro `FAILED`, execute `--resume-notification <event_key>` com a configuração de DynamoDB do ambiente. O comando reagenda o próprio registro e preserva o número total de tentativas.

Defina `Notifications__Enabled=true` quando o adaptador `IPaymentProvider` estiver registrado. O worker usa também `Orders__BaseUrl` e `Orders__ServiceAccountTokenFile` para consultar a versão aprovada e o estado da OS.

## Armazenamento DynamoDB

O Terraform em `terraform/` define cinco tabelas por ambiente. O índice `ChargesByOrder` lista o histórico de cobranças por `order_id` e `created_at`. Grave `created_at` em UTC ISO 8601, com formato e precisão uniformes, para preservar a ordem cronológica. A cobrança vigente vem de `OrderChargeState` pela chave `order_id`.

Cada ambiente usa seu backend. Depois do provisionamento, `terraform -chdir=terraform output -json dynamodb_environment` fornece os nomes das tabelas, do índice e da região para a configuração do workload. No EKS, o workload usa a ServiceAccount `pagamento` no namespace `pagamento` com a associação de Pod Identity da Infraestrutura.

O armazenamento de orçamentos usa as configurações `DynamoDb__Region`, `DynamoDb__QuotesTable` e `DynamoDb__IntegrationEventsTable`. As versões usam `order_id` e `version` numérica. Um registro interno na versão zero controla qual versão pode receber decisões e fica fora das consultas de orçamento.

A emissão e a decisão gravam suas mensagens pendentes na mesma transação do orçamento. Essas mensagens usam chaves `outbox#quote#...` e `record_type: OUTBOX` em `IntegrationEvents`, separadas das chaves de notificações do provedor. O `message_id` persistido é o que deve ser enviado nas publicações e retentativas.

`IPaymentLedger` usa `DynamoDb__ChargesTable`, `DynamoDb__OrderChargeStateTable`, `DynamoDb__PaymentsTable` e `DynamoDb__ChargesByOrderIndex` para cobrança e tentativas. O ponteiro da OS guarda a cobrança inicial para reentregas de `ReservationCompleted` e a cobrança vigente para substituição e quitação. O índice atende à consulta de histórico.

## Imagem e Kubernetes

~~~bash
docker build -t mecanica/pagamento:local .
kubectl kustomize deploy/kubernetes/overlays/hom
kubectl kustomize deploy/kubernetes/overlays/prd
~~~

O deploy aplica o digest de `mecanica/pagamento`. A API HTTP, o consumidor SQS e o publicador da outbox executam no mesmo processo. O ConfigMap fornece os nomes das tabelas, das filas e do Secret de JWT. Em Hom, configura também os Secrets do Mercado Pago, o identificador do caixa e o worker de notificações. O processo usa Pod Identity para ler os Secrets. Prd segue sem a integração do Mercado Pago até receber seu próprio caixa e Secrets.

`/health/startup` confirma a inicialização. `/health/live` verifica o processo. `/health/ready` verifica se as cinco tabelas e os índices `ChargesByOrder`, `OutboxWork` e `NotificationWork` estão ativos, com chamadas de leitura ao DynamoDB.

Uma quitação válida registra a tentativa, marca a cobrança vigente como paga e grava `PaymentConfirmed` em `IntegrationEvents` na mesma transação. O crédito de uma cobrança substituída ou uma tentativa adicional fica em `REVIEW_REQUIRED`. A devolução manual guarda uma operação por cobrança e só é admitida quando o crédito excedente e a quitação original pertencem a orders distintas do provedor.

`IntegrationEvents` também registra os avisos do provedor por `event_key`. Uma gravação condicional preserva o primeiro recebimento. O token e o prazo da tentativa controlam a aquisição, a conclusão e a retomada. Quando um aviso altera cobrança ou tentativa, o serviço grava a conclusão ou a falha do aviso na mesma transação dos efeitos financeiros.

## Publicador da outbox

`IntegrationEvents` usa o índice esparso `OutboxWork`. A posição ordena os registros pendentes pelo instante da próxima tentativa ou de expiração da tentativa ativa. Em `FAILED`, a posição é o `message_id` usado na retomada. Cada tentativa adquire o registro por uma atualização condicional na tabela.

Com o índice provisionado e ativo, habilite o publicador com `Outbox__Enabled=true` e configure `Outbox__Region`, `Outbox__QueueNames__OS` e `Outbox__QueueNames__CATALOG_STOCK` com a região e os nomes dos destinos. Os nomes vêm do mapa de roteamento da Infraestrutura. O workload usa as credenciais AWS de execução.

Após confirmação do SQS, o registro fica em `PUBLISHED`. As cinco tentativas usam o mesmo `message_id`, com intervalos de um, dois, quatro e oito segundos após falhas. Para reagendar um registro em `FAILED`, use o comando abaixo com as configurações DynamoDB do ambiente.

~~~bash
dotnet run --project src/GerenciamentoMecanicaPagamento --no-launch-profile -- --resume-outbox <message-id>
~~~

Os testes do publicador usam o DynamoDB Local. Para exercitar também o envio ao SQS, defina `SAGA_SQS_TEST_MANIFEST` com o caminho do `endpoints.json` gerado pelo perfil Docker da Saga em Infraestrutura.

### Verificação integrada da Saga

Com os repositórios de OS, Catálogo e Estoque, Pagamento e Infraestrutura na mesma pasta, inicie o perfil local de SQS em Infraestrutura com `python local/saga/sqs.py up`. Em Pagamento, aponte `SAGA_SQS_TEST_MANIFEST` para o `endpoints.json` desse perfil e execute:

```sh
dotnet test tests/GerenciamentoMecanicaPagamento.Tests -p:SagaIntegration=true --filter TestCategory=SagaIntegration
```

A suíte usa PostgreSQL descartável com databases de teste separados e DynamoDB Local. Ela aciona as operações dos serviços, publica pelas outboxes e controla o consumo do SQS por etapa. Atendimento e o provedor financeiro são simulados. Os testes da fronteira HTTP com Catálogo e Estoque são executados nas suítes de cada serviço.

## Build e execução local

Com o SDK .NET 10, execute na raiz do repositório.

```bash
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release
dotnet test GerenciamentoMecanicaPagamento.slnx -c Release
dotnet run --project src/GerenciamentoMecanicaPagamento --no-launch-profile -- --urls http://127.0.0.1:8080
```

O host responde em `GET /health/live`. Para rodar a suíte completa, mantenha o Docker disponível. Os testes de persistência sobem um container descartável do DynamoDB Local e verificam as consultas, a revisão, as transações e as decisões concorrentes.

### Cobertura de linhas

Com o `dotnet-coverage` disponível e as dependências locais dos testes acima em execução, rode na raiz:

```sh
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release
dotnet-coverage collect "dotnet test GerenciamentoMecanicaPagamento.slnx -c Release --no-build --no-restore" --settings coverage.config.xml --output artifacts/coverage/Pagamento.cobertura.xml --output-format cobertura
```

O relatório Cobertura conta as linhas executáveis e cobertas do assembly `GerenciamentoMecanicaPagamento`.
O filtro exclui assemblies de teste e dependências externas. O código marcado como gerado também fica fora da medição.

Para incluir os testes do SQS na coleta, defina `SAGA_SQS_TEST_MANIFEST` conforme a seção [Publicador da outbox](#publicador-da-outbox).

## Consumidor SQS

Ative o consumidor com `Inbox__Enabled=true`, `Inbox__Region` e `Inbox__QueueName`, usando o nome da fila de entrada deste serviço. Quando os dois processos estiverem ativos, configure a mesma região para `Inbox` e `Outbox`.

O consumidor usa long polling e confirma a mensagem após aplicar a transação ou identificar que o evento já foi processado ou superado. Mensagens que aguardam uma etapa e mensagens inválidas seguem a visibilidade e o redrive configurados na fila. Use `SAGA_SQS_TEST_MANIFEST` para testar com o perfil local da Saga.

Configure `CatalogStock__BaseUrl` com a URL base HTTPS de Catálogo e Estoque e `CatalogStock__ServiceAccountTokenFile` com o caminho absoluto do token projetado da ServiceAccount de Pagamento para a audiência `mecanica:catalogo-estoque`. O consumidor consulta `GET /internal/reservations/{order_id}` com timeout de dois segundos e lê o token a cada chamada.

Ao consumir `GenerateQuote`, Pagamento exige a reserva da mesma OS em `LOCKED` com o bloqueio da mensagem. A transação de emissão grava a versão, a confirmação `QuoteIssued` na outbox e o recibo da mensagem. Reentregas recuperam a emissão registrada sem reler a reserva. Falhas de leitura ou bloqueios divergentes seguem a política de reentrega da fila.


## Descarte

O fluxo manual de remoção de workloads e recursos próprios está descrito em [Descarte do ambiente](deploy/DESTROY.md).
