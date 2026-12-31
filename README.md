# Pagamento

## Responsabilidade

Pagamento mantém versões de orçamento, decisões do cliente, cobranças, tentativas de pagamento, notificações do provedor e confirmações financeiras em .NET 10/**DynamoDB**. Não usa PostgreSQL. OS mantém o ciclo operacional; Catálogo e Estoque fornece a reserva e seus valores; Atendimento fornece cadastro/titularidade; Pagamento decide e persiste os efeitos financeiros.

O serviço é proprietário das [cinco tabelas e quatro índices](terraform/dynamodb.tf), [entrada SQS/DLQ](terraform/sqs.tf), imagem, manifestos, consumidor, outbox e worker de notificações. Infraestrutura mantém cluster, namespace, Pod Identity, ingresso e referências de permissões. A aplicação não consulta bancos dos outros serviços.

## Arquitetura e integrações

[Visão geral](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/arquitetura/README.md) · [Topologia e proprietários](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/arquitetura/topologia.md) · [Integrações HTTP/SQS](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/arquitetura/integracoes.md)

| Integração | Contrato e autorização |
| --- | --- |
| Cliente → decisão/consulta financeira | JWT `Customer`, UUID do titular e cadastro ativo; decisões somente na versão vigente. |
| Compositor → consulta financeira | ServiceAccount `compositor`, audiência `mecanica:pagamento`, TokenReview. A resposta não inclui instruções de pagamento do cliente. |
| Pagamento → OS/Atendimento | Titularidade/estado por HTTP interno e cadastro por `/Customers`; token de ServiceAccount específico do receptor, lido a cada chamada. |
| Pagamento → Catálogo e Estoque | `GET /internal/reservations/{order_id}`, HTTPS interno, audiência `mecanica:catalogo-estoque`; reserva bloqueada com a operação da mensagem. |
| Pagamento ↔ Mercado Pago | Adaptador Orders de QR dinâmico, consulta/cancelamento/devolução; notificação assinada em `/webhooks/mercado-pago`. |

As [chamadas internas](src/GerenciamentoMecanicaPagamento/Infrastructure/OrderCustomerHttpAccess.cs) exigem URL base HTTPS e arquivo absoluto de token. `InternalTls__CaFile` fornece a CA interna, com validação do hostname. OS/Atendimento e a leitura da reserva têm timeout de dois segundos. O JWT do usuário não substitui ServiceAccount. O Gateway/Authorizer valida o JWT e sobrescreve o contexto. A API recebe UUID/papel somente no listener HTTP/8080 protegido; HTTPS/8443 não aceita cabeçalhos de usuário como autenticação.

### Orçamento, cobrança e pagamento

O orçamento congela descrições, quantidades e valores da reserva em **BRL**. Serviços usam horas × preço por hora; materiais usam o preço de referência. Cada preço unitário é arredondado para duas casas antes da multiplicação pela quantidade. Reemitir a mesma versão/bloqueio recupera a proposta persistida; repetir a mesma decisão vigente recupera o resultado original. Uma nova versão exige a revisão da anterior quando já emitida.

O ID local da cobrança é referência externa/chave de idempotência na criação da order do provedor. O ponteiro da OS distingue cobrança inicial e vigente. Uma quitação válida registra o pagamento, marca a cobrança vigente como paga e grava `PaymentConfirmed` na mesma transação. Crédito de cobrança substituída ou tentativa adicional segue `REVIEW_REQUIRED`. A devolução manual só admite excedente e quitação original pertencentes a orders distintas do provedor; não substitui a confirmação da quitação original.

### Dados e índices

Os nomes AWS seguem `mecanica-<hom|prd>-pagamento-<sufixo>`. O [Terraform](terraform/dynamodb.tf) provisiona capacidade sob demanda e os índices; `terraform -chdir=terraform output -json dynamodb_environment` fornece as referências do ambiente.

| Tabela / chave | Dados e índice |
| --- | --- |
| `quotes`: `order_id` + `version` numérica | Propostas e decisões. Versão zero é guarda interna. Índice esparso `QuoteDecisionWait`: `awaiting_partition` + `issued_at`, KEYS_ONLY, para as versões aguardando decisão. |
| `charges`: `charge_id` | Cobranças e vínculo com o provedor. `ChargesByOrder`: `order_id` + `created_at` UTC ISO 8601 uniforme. |
| `order-charge-state`: `order_id` | Ponteiros da cobrança inicial/vigente. |
| `payments`: `charge_id` + `provider_payment_id` | Tentativas, quitação e revisão de crédito. |
| `integration-events`: `event_key` | Notificações, recibos de inbox e outbox. Índices esparsos `OutboxWork` e `NotificationWork` organizam aquisições e retomadas. |

Emissão/decisão, recibo de consumo e mensagens correspondentes são gravados por transações locais DynamoDB. Registros `OUTBOX` usam chaves `outbox#quote#...`, separadas das notificações do provedor. A primeira notificação por `event_key` é preservada por escrita condicional. Tokens/prazos de aquisição controlam concorrência, expiração e conclusão das tentativas; notificações com efeitos financeiros são concluídas na mesma transação desses efeitos.

### Participação na Saga

| Mensagem consumida | Efeito e confirmação |
| --- | --- |
| `GenerateQuote` de OS | Exige reserva `LOCKED` da OS/bloqueio informados; persiste versão, recibo e `QuoteIssued` para OS. Reentrega recupera emissão sem reler a reserva. |
| `ReservationCompleted` de Catálogo e Estoque | Inicia a cobrança depois do consumo confirmado dos materiais, na versão aprovada. |

Pagamento publica `QuoteApproved` para OS; `QuoteRejected` e `QuoteChangesRequested` para Catálogo e Estoque; `CompensateQuote` para fechar emissão inviável e solicitar a recuperação da reserva; `PaymentConfirmed` para OS após conciliação do crédito. OS espera as confirmações dos proprietários para avançar. O fim técnico do reparo, isoladamente, não autoriza cobrança; um webhook recebido, isoladamente, não confirma pagamento.

A coreografia mantém decisões junto aos dados de cada proprietário. O publicador e os consumidores tratam reentregas por IDs/referências e estado, sem coordenador central escrevendo dados de outros serviços. [Sucesso, revisão, recusa e compensação](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/arquitetura/saga.md) · [Schemas/exemplos v1](contracts/sqs/README.md).

### Provedor e processamento de notificações

O [adaptador Mercado Pago](src/GerenciamentoMecanicaPagamento/Infrastructure/MercadoPagoOrdersClient.cs) já está implementado. Fora de `Bdd`, usa `https://api.mercadopago.com/`, timeout de dez segundos, sem redirecionamentos/cookies e com cabeçalhos redigidos dos logs. `MercadoPago__AccessTokenSecretId` e `MercadoPago__ExternalPosId` são configurados em conjunto; o segredo do webhook vem de `MercadoPago__WebhookSecretId`. Os valores dos Secrets são lidos por Pod Identity, sem colocar tokens/chaves no README, ConfigMap ou diagnóstico HTTP.

A assinatura HMAC normaliza somente o ID do manifesto para minúsculas; a URL e o corpo preservam o identificador original da order. A notificação é validada/registrada e o worker consulta o provedor para conciliar referências, valor, moeda e quitação. `Notifications__Enabled=true` requer provedor e acesso autorizado ao estado da OS. `NotificationWork` admite cinco tentativas por ciclo, com espera de 1, 2, 4 e 8 segundos; a retomada preserva o registro e o total de tentativas.

## Como executar localmente

Pré-requisitos: SDK .NET 10, Docker Linux iniciado (`docker info` deve responder), Python 3, AWS CLI v2 e OpenSSL no PATH. No Windows, o ensaio também localiza o OpenSSL do Git em `C:/Program Files/Git/usr/bin/openssl.exe`. Os comandos abaixo são PowerShell na raiz de Pagamento. O ensaio não usa credenciais da conta AWS nem o provedor real.

### Inicializar e conferir uma consulta financeira

```powershell
dotnet restore GerenciamentoMecanicaPagamento.slnx
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release
python tests/GerenciamentoMecanicaPagamento.Tests/LocalVerification/verify.py
if ($LASTEXITCODE -ne 0) { throw 'Falha no ensaio local de Pagamento.' }
```

O ensaio é um teste de integração manual e está no projeto de testes, para que a análise SonarQube o classifique como código de teste. O HTTP do DynamoDB Local é limitado ao endereço literal 127.0.0.1 e usa credenciais fictícias. O [ensaio local](tests/GerenciamentoMecanicaPagamento.Tests/LocalVerification/verify.py) cria DynamoDB Local **3.3.2** descartável, cinco tabelas/quatro índices e uma proposta `AWAITING_DECISION`, versão 1, R$ 20,00/BRL. Sobe o host real de Pagamento em HTTP/127.0.0.1:8080 e referências HTTPS simuladas de OS/Atendimento, com CA temporária e validação TLS. O cadastro ativo/titularidade são fixtures; não certificam TokenReview ou serviços reais. Não emite cobrança nem avança Saga.

Para verificar a validação do endereço do emulador, execute:

```powershell
python -B -m unittest discover -s tests/GerenciamentoMecanicaPagamento.Tests/LocalVerification -p 'test_*.py' -v
```

Resultado esperado: código de saída zero, índice `QuoteDecisionWait` com projeção KEYS_ONLY e uma versão aguardando decisão, probes startup/live/ready **200/Healthy**, consulta financeira com Customer **200**, orçamento versão 1/total 20/BRL e mesma consulta sem contexto do Gateway **401**. O script encerra host/referências/container e remove CA, chave privada e tokens temporários ao terminar, preservando `artifacts/local-payment/verification.json` e `host.log` fora do Git.

Para consultar manualmente, use `python tests/GerenciamentoMecanicaPagamento.Tests/LocalVerification/verify.py --serve`. Em outro terminal, na raiz do repositório:

```powershell
$paymentDemo = Get-Content -Raw artifacts/local-payment/verification.json | ConvertFrom-Json
$paymentHeaders = Get-Content -Raw $paymentDemo.customer_context_file | ConvertFrom-Json -AsHashtable
Invoke-RestMethod "$($paymentDemo.base_url)/Orders/22222222-2222-4222-8222-222222222222/payment-details" -Headers $paymentHeaders
```

O contexto de Gateway é sintético e fica somente no diretório temporário do ensaio isolado em loopback. `Ctrl+C` no terminal do ensaio encerra os recursos próprios. O endereço e o arquivo do contexto deixam de ser utilizáveis depois da limpeza. O orçamento foi inserido como fixture de leitura; para emitir/decidir/cobrar pela coreografia, execute as suítes abaixo.

| Configuração usada pelo host do ensaio | Valor/finalidade |
| --- | --- |
| `AWS_ENDPOINT_URL_DYNAMODB` | Endpoint HTTP **127.0.0.1/porta dinâmica** do container; lido pelo SDK AWS. |
| `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` | Valores fictícios `local`; não são credenciais da conta do projeto. |
| `DynamoDb__Region` | `us-east-1`. |
| `DynamoDb__QuotesTable`, `ChargesTable`, `OrderChargeStateTable`, `PaymentsTable`, `IntegrationEventsTable` | Nomes `mecanica-local-pagamento-*` das cinco tabelas criadas. Cada opção usa o prefixo `DynamoDb__`. |
| `DynamoDb__ChargesByOrderIndex` | `ChargesByOrder`; o schema inclui também `OutboxWork`/`NotificationWork` e `QuoteDecisionWait` (nome fixo). |
| `Orders__BaseUrl`, `Attendance__BaseUrl`, respectivos `ServiceAccountTokenFile` | HTTPS loopback e arquivo de token sintético aceito pelas referências simuladas. |
| `InternalTls__CaFile` | CA temporária; mantém validação da cadeia e hostname. |
| `Inbox__Enabled`, `Outbox__Enabled`, `Notifications__Enabled` | `false`; os workers não participam da consulta de leitura. |

O script remove referências AWS/runtime/provedor herdadas **no ambiente do subprocesso**, antes de fornecer a configuração local. Em EKS, o ConfigMap fornece referências e Pod Identity fornece acesso aos dados/Secrets próprios de Mercado Pago. O runtime não lê o Secret JWT; a validação do usuário fica no Gateway/Authorizer. O contexto manual do ensaio simula exclusivamente essa integração em loopback.

### Testar o provedor sem acesso ao Mercado Pago

O perfil `BddMercadoPago=true` compila o teste WireMock e reutiliza o simulador de Infraestrutura. Ele usa token/chave sintéticos e Secrets Manager simulado, cria a cobrança no adaptador real, confirma a order, recebe webhook assinado e verifica conciliação/`PaymentConfirmed`. Repositórios Infraestrutura e Pagamento devem estar lado a lado:

```powershell
dotnet test tests/GerenciamentoMecanicaPagamento.Tests -c Release -p:BddMercadoPago=true --filter 'FullyQualifiedName~MercadoPagoWireMockTests' --logger trx --results-directory artifacts/test-results/provider
```

O filtro acima verifica só o provedor; a coleta completa está na seção de testes. `ASPNETCORE_ENVIRONMENT=Bdd` permite `MercadoPago__OrdersBaseUrl` para o WireMock; fora desse ambiente a URL é fixa no provedor. Em host Bdd avulso, as referências `AccessTokenSecretId`/`WebhookSecretId` ainda precisam de um mecanismo de Secrets de teste: IDs fictícios sozinhos não substituem Secrets Manager. O teste configura essa dependência em memória. [Guia BDD central](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/tests/bdd/README.md).

### SQS local, URLs e credenciais

Na raiz de **Infraestrutura**, com Docker iniciado:

```powershell
python local/saga/sqs.py up --include-email --smoke
```

Na raiz de **Pagamento**:

```powershell
$env:SAGA_SQS_TEST_MANIFEST = (Resolve-Path ../GerenciamentoMecanicaInfraestrutura/.aws-emulator/saga/endpoints.json).Path
$sagaPayment = Get-Content -Raw $env:SAGA_SQS_TEST_MANIFEST | ConvertFrom-Json
$sagaPayment.endpoint
$sagaPayment.queues.pagamento.queue_url
$sagaPayment.routes.QuoteIssued
$sagaPayment.routes.QuoteRejected
$sagaPayment.routes.PaymentConfirmed
```

[Guia central da Saga](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/local/saga/README.md): endpoint `https://127.0.0.1:9297`, região `us-east-1`, conta `000000000000`. O manifesto contém URLs/ARNs, `credentials_file`, `config_file` e `ca_bundle` da instância. [SagaInboxTransport](tests/GerenciamentoMecanicaPagamento.Tests/SagaInboxTransport.cs) e [testes da outbox](tests/GerenciamentoMecanicaPagamento.Tests/DynamoDbOutboxTests.cs) carregam as credenciais/CA nos clientes locais, mantendo TLS e validando host/conta.

`SAGA_SQS_TEST_MANIFEST` é configuração das **suítes**. O host não carrega endpoint/CA desse manifesto automaticamente. O percurso suportado deste guia usa os componentes de produção pelas suítes, com persistência real local; um host avulso ligado ao emulador não foi validado. Os workers em AWS usam `Inbox__Enabled/Region/QueueName`, `Outbox__Enabled/Region` e `Outbox__QueueNames__OS`/`Outbox__QueueNames__CATALOG_STOCK`; Inbox/Outbox devem ter a mesma região.

A fila de Pagamento/DLQ tem cinco recebimentos, visibilidade de 60 segundos e retenção de quatro/14 dias. O consumidor confirma após transação/repetição/etapa superada; dependências pendentes ou mensagens inválidas seguem visibilidade/redrive. Não execute suítes concorrentes nas mesmas filas. Ao terminar, use `python local/saga/sqs.py down` na raiz de Infraestrutura e remova `SAGA_SQS_TEST_MANIFEST` da sessão. Recriar o perfil troca credenciais/CA e descarta as filas.

## Contratos da API

| Operação | Regra e contrato |
| --- | --- |
| `PATCH /Orders/{order_id}/quotes/{quote_version}/decision` | Customer titular ativo; `approved: true/false`; decisão vigente/idempotente. [OpenAPI versionado](contracts/http/v1/quote-decisions.openapi.yaml). |
| `POST .../request-changes` | Solicita revisão, com comentário opcional; o mesmo contrato de decisões. |
| `GET /Orders/{order_id}/payment-details` | Customer titular ativo ou Compositor; orçamento, cobrança vigente, pagamento confirmado. `Cache-Control: no-store`; instruções QR só para Customer e cobrança pendente não expirada. [Contrato](contracts/http/v1/payment-details.openapi.yaml). |
| `POST /webhooks/mercado-pago` | Sem JWT de usuário, com assinatura HMAC obrigatória; valida e registra notificação para processamento. [Contrato](contracts/http/v1/mercado-pago-webhook.openapi.yaml). |

A consulta retorna 404 para OS ausente/de outro titular, 403 para cadastro inativo e 503 quando dependência/dados financeiros não podem ser verificados. Perfil Mechanic não substitui Customer/Compositor. A resposta financeira não expõe tokens do provedor, campos de revisão interna ou instruções QR ao Compositor.

[Contratos SQS](contracts/sqs/README.md) mantêm schemas/exemplos por `message_type`/`schema_version`. O [gerador público](src/GerenciamentoMecanicaPagamento/PublicOpenApi.cs) produz OpenAPI 3.0 a partir do código, excluindo saúde/interno e declarando Bearer nas operações protegidas. Com o host encerrado e as configurações locais necessárias disponíveis:

```powershell
$env:DynamoDb__Region = 'us-east-1'
$paymentOpenApi = Join-Path (Get-Location) 'artifacts/openapi/pagamento'
dotnet build src/GerenciamentoMecanicaPagamento/GerenciamentoMecanicaPagamento.csproj -c Release -p:OpenApiGenerateDocuments=true "-p:OpenApiDocumentsDirectory=$paymentOpenApi"
```

Saída: `openapi.json`. A release deve preservar o contrato da revisão testada. O host não publica uma UI Swagger por padrão. Postman central e Swagger estático da release dependem das REQ-11-09/REQ-11-10; os vínculos definitivos serão adicionados quando publicados.

## Build e deploy

[Dockerfile](Dockerfile) · [Deployment](deploy/kubernetes/base/deployment.yaml) · [Services/ServiceAccount/configuração](deploy/kubernetes/base) · [Hom](deploy/kubernetes/overlays/hom) · [Prd](deploy/kubernetes/overlays/prd)

```powershell
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release
docker build -t mecanica/pagamento:local .
kubectl kustomize deploy/kubernetes/overlays/hom
kubectl kustomize deploy/kubernetes/overlays/prd
```

| Workflow | Finalidade |
| --- | --- |
| [CI](.github/workflows/ci.yml) | Build/testes/cobertura/SQS, quality gate, OpenAPI, imagem e overlays pelo workflow comum fixado em SHA. |
| [Deploy](.github/workflows/deploy.yml) | Imagem `mecanica/pagamento` por digest, namespace/Deployment/container `pagamento`, configuração e rollout; evidência `service-deploy.json`. |
| [Destroy](.github/workflows/destroy.yml) | Manual, fases `workload` e `resources`; [ordem e recursos próprios](deploy/DESTROY.md). |

`develop → hom`, `main → prd`; deploy manual ou push quando `DEPLOY_AUTO_HOM`/`DEPLOY_AUTO_PRD` está habilitada. A revisão deve estar integrada/testada e suas dependências prontas. A fase workload não cria automaticamente tabelas/filas: o proprietário deve provisionar o Terraform com backend/tfvars do ambiente antes do consumo. Não há inicialização SQL de Pagamento.

A API, consumidor, outbox e notificações executam no mesmo processo. `/health/startup` e `/health/live` verificam processo; `/health/ready` descreve as cinco tabelas e verifica `ChargesByOrder`, `OutboxWork` e `NotificationWork` ativos. O workload usa ServiceAccount `pagamento`/Pod Identity, HTTPS interno 8443 e ingresso público NLB 8084 → NodePort 30084 → Pod HTTP 8080.

Hom configura referências de Secrets/caixa e habilita notificações do Mercado Pago. Prd não habilita essa integração até receber seu próprio caixa e Secrets. O descarte remove workload antes dos dados próprios, após ausência dos consumidores; preserva o namespace da base.

## Testes e evidências

Docker Linux é obrigatório para persistência. As fixtures criam DynamoDB Local 3.3.2; o perfil `SagaIntegration=true` acrescenta PostgreSQL 16.15 e projetos/SQLs de OS/Catálogo e Estoque lado a lado. Atendimento e o provedor da Saga integrada são simulados. O perfil WireMock exercita o adaptador real contra provedor/Secrets simulados. Não há pagamento externo nesta rodada.

Com o perfil SQS novo e o manifesto preparado, execute a solução completa **sem filtro**:

```powershell
dotnet test GerenciamentoMecanicaPagamento.slnx -c Release -p:SagaIntegration=true -p:BddMercadoPago=true --logger trx --results-directory artifacts/test-results/full
```

Os perfis são condicionais no [projeto de testes](tests/GerenciamentoMecanicaPagamento.Tests/GerenciamentoMecanicaPagamento.Tests.csproj); sem as propriedades, esses casos não são compilados. `--include-email` é necessário para os avisos operacionais de OS na Saga integrada. Suíte verde com SQS ignorado ou perfis omitidos não comprova a execução acima. SMTP/handler de Email e cenários BDD pelo Gateway em Hom têm aceites próprios.

### Cobertura de linhas

O mínimo é **80% das linhas de produção de Pagamento**. [coverage.config.xml](coverage.config.xml) mede `GerenciamentoMecanicaPagamento.dll`, excluindo testes/dependências e código marcado como gerado. Com `dotnet-coverage` disponível:

```powershell
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release -p:SagaIntegration=true -p:BddMercadoPago=true
dotnet-coverage collect 'dotnet test GerenciamentoMecanicaPagamento.slnx -c Release -p:SagaIntegration=true -p:BddMercadoPago=true --no-build --no-restore --logger trx --results-directory artifacts/test-results/full' --settings coverage.config.xml --output artifacts/coverage/Pagamento.cobertura.xml --output-format cobertura
```

O relatório informa linhas executáveis/cobertas, percentual e assembly. Uma coleta falha/parcial ou testes ignorados não atendem ao aceite; preserve TRX, relatório, comando e revisões dos serviços/Infraestrutura na entrega.

### Retomadas operacionais

O publicador usa `OutboxWork`, aquisição condicional, cinco tentativas e intervalos de 1, 2, 4 e 8 segundos, preservando `message_id`; a confirmação deixa `PUBLISHED`, esgotamento deixa `FAILED`. Com a configuração DynamoDB do ambiente, os comandos de retomada atuam no registro original:

```powershell
dotnet run --project src/GerenciamentoMecanicaPagamento --no-launch-profile -- --resume-outbox 'UUID-DA-MENSAGEM'
dotnet run --project src/GerenciamentoMecanicaPagamento --no-launch-profile -- --resume-notification 'EVENT_KEY-FAILED'
```

Os comandos `--compensate-quote <order_id> <lock_operation_id>`, `--replace-charge <charge_id>`, `--cancel-charge <charge_id>` e `--refund-charge <charge_id>` são operações explícitas com pré-condições e retorno do provedor quando aplicável. Não são passos do ensaio local de leitura. [Recuperação, conciliação, redrive e compensação](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/operations/saga-recovery.md).

### Evidência local e versão entregue

[Registro da REQ-11-05](docs/evidencias/req-11-05-verificacao-local.md) identifica revisões, comandos, resultados e limites efetivamente observados. Artefatos locais em `artifacts/req-11-05/` e `artifacts/local-payment/`, ignorados pelo Git.

| Evidência da entrega | Estado |
| --- | --- |
| Release/tag/commit integrado | Release definitiva pendente. A revisão implantada em Hom está identificada abaixo. |
| Testes/cobertura preservados | [Relatório da CI em Hom](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/50695818815/artifacts/17394745473) conferido. Preservação na release definitiva pendente. |
| OpenAPI da release | [Contratos da revisão testada](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/50695818815/artifacts/17393862633) conferidos, com SHA-256 igual ao da definição de Hom. Vínculo à release definitiva pendente. |
| Deploy Hom | Deploy e rollout de [Pagamento](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/50836215575/attempts/1) confirmados em Hom. SHA e digest detalhados abaixo. |
| BDD pelo Gateway / identidade AWS | [BDD integrado em Hom](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/actions/runs/50944499614) aprovado, assim como o fluxo Postman com webhook real (REQ-11-09) e os acessos de runtime próprios e negados (REQ-09-15). Resta a prova negativa com role OIDC de deploy. |
| Postman e Swagger centrais | [Coleção nativa e lock do candidato](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/tree/0f52191e1b588bad1dd8178ad263c22d4039bada/postman) e [Swagger público](https://pknfelps.github.io/GerenciamentoMecanicaInfraestrutura/) disponíveis. Candidato fase4-2026-12-27-rc1 com 43 operações; o aceite integrado anterior e as revisões de Hom abaixo permanecem históricos. Vínculo à release final pendente. |

### Evidências da revisão implantada em Hom (21/12/2026)

Revisão integrada [`254e5f1c526fd2a995ed7a867e4dc094ef58802c`](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/commit/254e5f1c526fd2a995ed7a867e4dc094ef58802c) e revisão testada `2bf36ec8c731fc02988686efb41af1425ea6374b`. A [CI do PR #20](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/50695818815/attempts/1) foi aprovada com Quality Gate, build, testes, manifestos e publicação do OpenAPI. Os registros originais de deploy correspondem aos SHAs e digests dos workloads conferidos em Hom em 22/12/2026.

| Componente | Testes aprovados | Cobertura de linhas |
| --- | ---: | ---: |
| Pagamento | 318, zero falhos/ignorados | 3143/3633 (86,51%) |

- [Artefato de testes e cobertura](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/50695818815/artifacts/17394745473), SHA-256 do ZIP `cf144d987dd0c2ed944e995b4a77807bde5823aae63ce41277d63ec91a7227bb`.
- [Artefato OpenAPI](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/50695818815/artifacts/17393862633), SHA-256 do ZIP `b7c697c94476e946784e258d552aa8a21c62112c75898f575eef334318064ec9`. Os documentos OpenAPI 3.0.4 correspondem aos hashes e às rotas avaliadas pelo Gateway.
  - Pagamento: 4 operações, SHA-256 `791d078b7eca6a190c5628461c4a033d709950f5ae05c0e9d01277ea708d9694`.
- Pagamento: [registro do deploy](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/50836215575/artifacts/17452667060), imagem `sha256:85a4f725a2dba99b6ccb381dcb6a335b1b3dc32fa87e7845751713e7ec07db36`, rollout verificado e réplica atual pronta (1/1).

Os artefatos de CI estavam disponíveis na conferência, com retenção até 20/03/2027. Os hashes foram conferidos e as cópias foram preservadas localmente. A vinculação à release definitiva e a preservação nela permanecem pendentes. O Gateway avaliado segue no mesmo deployment.

[Modelo/checklist comuns](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/documentacao/README.md). Links de Infraestrutura fixam uma revisão publicada, conferida na auditoria documental da REQ-11-11. A tarefa permanece em revisão enquanto faltarem os aceites da versão entregue.

### Pacote de cobertura conferido — REQ-06-08

SHA efetivamente testado pela CI: `946cca5d06ba5d97238c7b12bf248737d4efccfb`. Candidato conferido nesta preparação: `fb59f65b86a895d598a8dba8ace26c54dc85dae6`. São revisões distintas: a comparação Git confirmou igualdade de todos os arquivos de produção, testes, projetos/dependências, filtros e demais entradas rastreadas, com exceção dos caminhos explicitamente fora da coleta listados no manifesto. As diferenças atuais são somente o pin de deploy/validação de acesso da REQ-09-02 e sua documentação; não foi alegada igualdade da árvore Git inteira.

| Componente | Testes aprovados | Linhas Cobertura | Cobertura |
| --- | ---: | ---: | ---: |
| Pagamento | 355 | 3164/3639 | 86.95% |

[Relatórios/proveniência](docs/evidencias/req-06-08-cobertura-atual.md) · [Manifesto](docs/evidencias/req-06-08-cobertura-atual.json) · [Artefato original da CI](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/52307287075/artifacts/18054917107). ZIP local `coverage-pagamento-946cca5d06ba5d97238c7b12bf248737d4efccfb.zip`, SHA-256 `6dda63ac7e9121721d2e05bbb670e7847b9786ef5904d5dde91336e9a2279ede`; anexo na release e URL definitiva pendentes. Validação desta rodada é local sobre relatórios preservados, sem nova execução de testes da aplicação, CI, deploy ou Hom.

### Coleta local histórica — REQ-06-08 (27/12/2026)

Coleta local completa em 27/12/2026 no SHA `b87f240f3e8092346738ac24d868ecc91b76e4c8`, antes desta alteração documental. SDK 10.0.402, dotnet-coverage 18.8.0 e Docker local; sem filtro de testes, sem falhas ou ignorados. Não é evidência de uma nova execução de CI ou deploy de Hom.

| Componente | Testes aprovados | Linhas cobertas / executáveis | Cobertura |
| --- | ---: | ---: | ---: |
| Pagamento | 337 | 3206/3696 | 86.74% |

[Relatório e reprodução](docs/evidencias/req-06-08-cobertura-local.md) · [Manifesto do pacote](docs/evidencias/req-06-08-cobertura-local.json). Pacote de revisão `coverage-pagamento-b87f240f3e8092346738ac24d868ecc91b76e4c8.zip`, SHA-256 `9633999257c5676536e530c35785fe617197600e65557c462ffed58c2d70d538`. Publicação/anexo na release correspondente e o link definitivo continuam pendentes.

## Instrumentação dos fluxos HTTP

Verificação local da REQ-10-02: **290 testes completos aprovados, zero falhos/ignorados; 85,68% de cobertura**.

O [guia de observabilidade](docs/observabilidade.md) descreve identidade, configuração OTLP, propagação W3C, sanitização, testes completos e o aceite integrado da próxima subida de Hom. [Evidência da REQ-10-02](docs/evidencias/req-10-02.md).

A REQ-10-03 persiste o contexto W3C junto da outbox e o publica como atributo SQS, preservando-o nas retentativas e na retomada. Cada tentativa tem seu próprio span: [contrato e reprodução](docs/observabilidade.md#contexto-durável-e-publicação-sqs--req-10-03) e [resultados completos/capturas locais](docs/evidencias/req-10-03.md). A correlação do consumo está descrita na seção da REQ-10-04 abaixo; o aceite integrado permanece na próxima subida de Hom.

A REQ-10-06 mede volume/idade das versões aguardando e duração da espera por resultado da decisão, com índice esparso e coleta em segundo plano. [Contrato e consultas](docs/observabilidade-espera-orcamento.md) · [Evidências completas](docs/evidencias/req-10-06.md). IDs de caso ficam em logs/traces; gauges globais não devem ser somados entre réplicas e precisam ser interpretados com a defasagem da coleta.


### Sinais de falha, retentativa e compensação

A REQ-10-07 acrescenta resultados operacionais com dimensões fechadas e correlação em logs/traces. Consulte o [contrato dos sinais](docs/observabilidade-falhas.md) e as [evidências locais](docs/evidencias/req-10-07.md). O Collector de e-mail está configurado somente para Hom, conforme autorização do usuário; Prd permanece sem a nova ativação e permissões. Ingestão real continua dependente da próxima subida de Hom, sem deploy nesta tarefa.

### Correlação do consumo SQS — REQ-10-04

Cada mensagem processada gera um span Consumer em Mecanica.Inbox, com nome fixo sqs process. O worker solicita somente o atributo traceparent e usa o contexto W3C válido como pai. Contexto ausente ou inválido inicia um trace novo, isolado da atividade ambiente do polling. O retorno do handler e a confirmação no SQS continuam determinando ACK e retentativa.

O span preserva messaging.message.id com o UUID técnico do SQS, message_id com o identificador do envelope, order_id e o resultado acknowledged/retry/failed/cancelled. Identificadores entram em logs/traces. Baggage, tracestate, atributos livres, conteúdo da mensagem e detalhes de exceção são sanitizados na exportação. As métricas conservam suas dimensões fechadas.

As regressões cobrem o PollOnceAsync, o contexto válido/ausente/inválido, falha no ACK, retentativa, restauração do contexto ambiente e sanitização. A suíte completa usa o perfil SQS local e as dependências Docker documentadas acima. O aceite de correlação no New Relic real permanece para o próximo provisionamento de Hom.


### Vínculos da documentação — REQ-11-11

Na conferência de 27/12/2026, as referências comuns foram corrigidas para um commit publicado de Infraestrutura; o commit anterior retornava 404 no GitHub. A coleção nativa já está integrada e o Swagger público apresenta o candidato fase4-2026-12-27-rc1. A mudança é somente documental, sem novo build/teste/deploy da aplicação. Os relatórios e digests históricos acima continuam associados às revisões efetivamente testadas/implantadas; não comprovam um rollout do código atual. Releases e aceites da versão final permanecem pendentes. [Checklist e auditoria](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/documentacao/checklist-artefatos.md).

## Validação manual do isolamento de deploy

O workflow existente oferece `operation: validate-access` para conferir a role real no namespace próprio e a negação nos demais, usando dry-run no servidor. Somente disparo manual em `develop/hom`; o padrão continua `deploy`. [Preparação, ordem de integração e aceite pendente em Hom](docs/evidencias/req-09-02-workflows.md).

## Gates de prontidão da subida

Os contratos da REQ-09-12 distinguem base, dados, aplicações e entrada pública e bloqueiam o avanço diante de dependência incompleta ou de outra revisão. [Alterações deste proprietário, integração e aceite em Hom](docs/evidencias/req-09-12-prontidao.md).

## Coordenação do ciclo de ambiente

A [preparação da REQ-08-10](docs/evidencias/req-08-10-coordenacao.md) integra as entradas proprietárias ao coordenador com revisão congelada e trava global. O aceite integrado fica para o próximo ciclo autorizado de Hom.

## Autenticação por contexto do Gateway — REQ-03-22

O runtime aceita um UUID e um papel reconhecido, únicos, somente no listener HTTP/8080 protegido pelo ingresso do NLB privado. HTTPS/8443 mantém ServiceAccount/TokenReview e não aceita os cabeçalhos como identidade de usuário. Autorizações Customer, titularidade, cadastro ativo e escopo do Compositor permanecem obrigatórias. [Contrato e validações locais](docs/evidencias/req-03-22-contexto-gateway.md). O aceite integrado fica para o próximo Hom autorizado.

### Anexos do ciclo de entrega — REQ-08-12

[Deploy/CI, SHAs, digests e anexos preparados](docs/evidencias/req-08-12-ciclo-entrega.md) · [Manifesto e publicação pendente](docs/evidencias/req-08-12-ciclo-entrega.json). Evidências históricas de Hom preservadas; links definitivos de release serão preenchidos após autorização/publicação.
