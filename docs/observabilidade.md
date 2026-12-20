# Instrumentação OpenTelemetry — REQ-10-02/03/06

[README](../README.md) · [Tarefa no Notion](https://app.notion.com/p/42490f7d0db6812ba126fc27eab3587a) · [Implementação](../src/Shared/ServiceTelemetry.cs) · [Testes](../tests/Shared/ServiceTelemetryTests.cs)

O adaptador interno é versionado com o proprietário do serviço, seguindo o padrão dos outros arquivos `src/Shared`. A base da REQ-10-02 foi verificada nos quatro proprietários; a REQ-10-03 acrescenta a sanitização de spans de publicação nas cópias de OS, Catálogo/Estoque e Pagamento; em OS o arquivo é compilado separadamente na API e no Compositor. A REQ-10-06 estende a cópia de Pagamento com o meter e os campos técnicos de espera por decisão; as cópias dos demais proprietários mantêm suas próprias versões. Não há dependência binária entre os serviços para iniciar a observabilidade.

## Identidade e configuração

| Executável | service.name |
| --- | --- |
| Atendimento | `mecanica-atendimento` |
| OS | `mecanica-os` |
| Catálogo e Estoque | `mecanica-catalogo-estoque` |
| Pagamento | `mecanica-pagamento` |
| Compositor | `mecanica-compositor` |

O nome é definido na inicialização do executável. `service.namespace` é `mecanica`; a versão usa o SHA presente em `AssemblyInformationalVersion`, ou `local` na ausência de metadados de revisão. Uma compilação local com mudanças ainda não commitadas não comprova uma revisão implantada. A revisão definitiva será a da imagem construída/publicada na entrega.

Os overlays Hom/Prd habilitam `Telemetry__Enabled=true`, definem `Runtime__Environment=hom|prd` e usam `OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector.observability.svc.cluster.local:4318` com `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`. A API e o Compositor recebem `K8S_POD_UID` pela Downward API e o nome do container. O Collector aplica ambiente/cluster do overlay e completa os metadados Kubernetes disponíveis.

Não há License Key nos workloads: autenticação no New Relic pertence ao Collector. O adaptador rejeita endpoint com credenciais/query/fragmento, cabeçalhos OTLP e overrides de endpoint/protocolo por sinal. Atributos de recurso arbitrários de `OTEL_RESOURCE_ATTRIBUTES` não são usados; os campos de identidade são construídos explicitamente. O hostname do endpoint faz parte da configuração autorizada do ambiente; a validação de formato não é um controle de autorização de egresso.

Localmente a exportação fica desligada quando `Telemetry:Enabled` está ausente/false. Para um Collector local já iniciado, use, na execução do projeto correspondente:

```powershell
dotnet run --project CAMINHO_DO_PROJETO -- --Telemetry:Enabled=true --OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4318 --OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
```

Mantenha as demais configurações locais do serviço descritas no README. Não habilite workers para destinos externos de produção em um ensaio local.

## Traces, métricas e logs

HTTP de entrada e HttpClient de saída geram spans com propagação **somente traceparent W3C**. O adaptador configura tanto o propagador do SDK quanto o nativo do .NET 10; `baggage` e `tracestate` não são transportados para a dependência. Contexto inválido permite um novo trace, sem bloquear a operação. O sampler respeita a decisão do pai e descarta sondas de saúde; as rotas de health também desabilitam as métricas HTTP.

Npgsql usa a fonte de Activity nativa. Não foi acrescentada uma dependência de PostgreSQL a Pagamento ou ao Compositor. As chamadas HTTP de dependência, incluindo o transporte HTTP dos SDKs quando observado pelo runtime, permanecem visíveis sem URL/credenciais. A REQ-10-03 acrescenta spans de publicação SQS. A instrumentação de consumo pertence à REQ-10-04; isso não constitui instrumentação semântica completa de Invoke/DynamoDB.

O processador remove tags arbitrárias, URL/path/query reais, headers, payloads, SQL, baggage, tracestate e metadados dos links. Mantém método normalizado, status HTTP, template de rota de servidor, dependência lógica de uma lista fechada e operação SQL reconhecida. Nomes de spans e descrições de erro são técnicos; eventos também recebem texto fixo. Não há captura de corpo de negócio nem stacktrace exportado.

As métricas incluem HTTP de servidor, runtime, Npgsql e o meter de integrações existente quando emitido pelo componente. Views restringem as dimensões HTTP/DB/integrações; exemplares ficam desligados para não transportar atributos descartados. A coleta não assina o meter HTTP de cliente, evitando incluir o tráfego do próprio exporter. Métricas usam temporalidade delta, intervalo de 30 s e timeout de exportação de 3 s. A REQ-10-06 acrescenta espera por decisão em Pagamento, descrita no guia abaixo. Etapas de OS estão na REQ-10-05 e falhas/compensações específicas seguem na REQ-10-07.

Console e OTLP usam logs estruturados restritos. O conteúdo livre/formatado da mensagem, a exceção bruta e os scopes não são exportados. O corpo é fixo; identificadores UUID de OS/mensagem/operação/cobrança e versão positiva de orçamento podem ser preservados, além do tipo da exceção. Console inclui serviço, ambiente, horário, severidade, event_id e trace_id/span_id atuais. O OTLP usa a correlação nativa do LogRecord. Essa redução intencional exige consultar traces/event_id e a origem do log, em vez de depender de textos arbitrários com dados de negócio.

## Reprodução e evidências locais

Docker Linux deve estar em execução. Os testes `ServiceTelemetryTests` pertencem à suíte de cada executável: configuração inválida é recusada, propagação SDK/nativa é verificada por HTTP real, os três payloads OTLP/protobuf são efetivamente recebidos em loopback e inspecionados. Um marcador privado é inserido em caminho/query, log/erro, baggage/tracestate e atributos de recurso reais do processo; não pode aparecer em nenhum payload exportado. O teste também exige template de rota e nomes/ambiente/Pod corretos. Os projetos PostgreSQL executam um SELECT real com valor privado e conferem a ausência do SQL/valor no span.

O filtro abaixo é útil para desenvolvimento e não substitui a suíte completa:

```powershell
dotnet test -c Release --filter 'FullyQualifiedName~ServiceTelemetryTests'
```

Para aceite local, execute a solução completa com os pré-requisitos e perfis do README: PostgreSQL/Testcontainers, manifesto SQS para OS/Catálogo/Pagamento e os perfis SagaIntegration/BddMercadoPago de Pagamento. A configuração de cobertura existente inclui o adaptador; não há exclusão dos novos arquivos. Os resultados desta tarefa ficam em `artifacts/req-10-02/accepted-full` e `accepted-coverage.cobertura.xml`, fora do Git. A [evidência versionada](evidencias/req-10-02.md) resume os resultados.

## Integração da entrega

O checkout local de [Infraestrutura](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura) contém a configuração do Collector da REQ-10-01 (commit local `6e41394`); seu vínculo à entrega dependerá da publicação da revisão correspondente. Hom estava desmontado nesta implementação. Os testes locais não comprovam alcance real entre namespaces, Pod Identity/Secret, egresso ou ingestão no New Relic.

Na próxima subida, conferir SHA/digest e os cinco nomes de serviço, executar um fluxo HTTP entre proprietários e consultar a mesma trace_id no destino, com ambiente/Pod/versionamento corretos e sem dados sensíveis. A confirmação de ingestão do Collector fica na REQ-10-01 e as evidências integradas da Saga na REQ-10-11. A persistência e a publicação do contexto original nas outboxes estão descritas abaixo. O envelope JSON de negócio e suas versões continuam preservados.

AuthFunction mantém sua instrumentação/sanitização e Collector da extensão, separados do EKS. EmailFunction e correlação de consumo/e-mail seguem no escopo próprio da REQ-10-04. Não se redirecionaram as Lambdas ao Collector EKS nem se modificaram seus recursos nesta tarefa.

## Contexto durável e publicação SQS — REQ-10-03

[Implementação](../src/Shared/OutboxTelemetry.cs) · [Evidência e resultados](evidencias/req-10-03.md) · [Tarefa](https://app.notion.com/p/42490f7d0db681559b8ee631eabb6fa9)

O produtor grava `trace_parent` na mesma transação do evento da outbox. Em PostgreSQL é uma coluna obrigatória de `order_outbox`/`reservation_outbox`, com validação de formato e IDs não nulos; em DynamoDB é atributo do item OUTBOX incluído no TransactWriteItems. Não integra o payload JSON de negócio. O contexto captura somente IDs/flags W3C da atividade corrente; sem atividade W3C válida, é criado um contexto técnico novo. Baggage e tracestate não são persistidos nem enviados.

Cada chamada do publicador que adquire um registro cria um span `sqs publish`, fonte `Mecanica.Outbox`, tipo Producer, quando a telemetria/amostragem o permitem. O pai explícito é o contexto original persistido, mesmo se o worker estiver executando outra atividade. O span cobre preparação, envio e atualização durável do estado: confirmação SQS e gravação bem-sucedida geram Ok; falha ou perda de lease gera Error com descrição fixa. SDK retries internos permanecem dentro dessa tentativa lógica.

O SendMessage envia exatamente o atributo `traceparent`, DataType `String`, com o valor original persistido. Ele não recebe o span_id de cada tentativa: as tentativas são filhas do contexto original e têm IDs distintos. Falha, retomada de FAILED e renovação/reaquisição do lease mantêm message_id e contexto. O contador já existente reinicia após retomada; não é um identificador global de tentativa. A preparação de SendEmail pode atualizar o corpo segundo o contrato existente, preservando o metadado W3C.

Os spans permitem apenas sistema/operação constantes, UUID de mensagem/OS, número positivo da tentativa e tipo técnico fixo de erro, além dos IDs nativos do trace. URL/fila, corpo, contato, headers livres, baggage e tracestate são removidos. Não se acrescentaram IDs às métricas nem dependência entre assemblies dos serviços. Atendimento não publica nessas outboxes; Compositor compila a versão de sanitização de OS, mas não recebe o adaptador de publicação.

Os Init.sql atualizados seguem o provisionamento limpo já adotado pelo projeto. Não executar o schema novo sobre um banco provisionado anteriormente nem iniciar publicadores novos com itens antigos sem `trace_parent`: não foi criada migração ou backfill. A próxima subida de Hom recria os bancos/recursos vazios conforme o procedimento existente.

Para repetir a verificação, iniciar Docker e preparar o perfil SQS local de Infraestrutura com `local/saga/sqs.py up --include-email --smoke`. Definir `SAGA_SQS_TEST_MANIFEST` para o manifesto gerado, executar uma solução por vez e usar os perfis completos indicados no README (incluindo SagaIntegration e BddMercadoPago em Pagamento). A variável opcional `OUTBOX_TRACE_EVIDENCE_DIRECTORY` indica onde os testes salvam as projeções técnicas efetivamente recebidas no SQS e os spans exportados em memória. Os arquivos brutos/credenciais do emulador ficam fora do Git. Consumo e EmailFunction serão correlacionados na REQ-10-04; ingestão externa e o fluxo provisionado continuam pendentes de Hom nas REQs 10-01/11.

## Espera por decisão — REQ-10-06

O [guia de espera por orçamento](observabilidade-espera-orcamento.md) descreve volume, idade, defasagem da coleta, duração por versão/resultado, índice e IAM restritos, dimensões fechadas e consultas de referência. A [evidência local](evidencias/req-10-06.md) distingue a verificação completa em Docker do aceite integrado da próxima subida.


## Extensão REQ-10-07

O meter `Mecanica.Operations` e o evento de log 2070 observam resultados operacionais após as confirmações persistentes. O sanitizador preserva operação, resultado, estado e tentativa validados, além dos identificadores técnicos conhecidos. [Contrato e limites](observabilidade-falhas.md).
