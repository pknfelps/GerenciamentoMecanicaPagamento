# Instrumentação OpenTelemetry — REQ-10-02

[README](../README.md) · [Tarefa no Notion](https://app.notion.com/p/42490f7d0db6812ba126fc27eab3587a) · [Implementação](../src/Shared/ServiceTelemetry.cs) · [Testes](../tests/Shared/ServiceTelemetryTests.cs)

O adaptador interno é versionado com o proprietário do serviço, seguindo o padrão dos outros arquivos `src/Shared`. As quatro cópias têm o mesmo conteúdo; em OS o arquivo é compilado separadamente na API e no Compositor. Não há dependência binária entre os serviços para iniciar a observabilidade.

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

Npgsql usa a fonte de Activity nativa. Não foi acrescentada uma dependência de PostgreSQL a Pagamento ou ao Compositor. As chamadas HTTP de dependência, incluindo o transporte HTTP dos SDKs quando observado pelo runtime, permanecem visíveis sem URL/credenciais. Isso não constitui instrumentação semântica completa de Invoke/DynamoDB/SQS; spans de envio/consumo e métricas específicas seguem nas tarefas seguintes da REQ-10.

O processador remove tags arbitrárias, URL/path/query reais, headers, payloads, SQL, baggage, tracestate e metadados dos links. Mantém método normalizado, status HTTP, template de rota de servidor, dependência lógica de uma lista fechada e operação SQL reconhecida. Nomes de spans e descrições de erro são técnicos; eventos também recebem texto fixo. Não há captura de corpo de negócio nem stacktrace exportado.

As métricas incluem HTTP de servidor, runtime, Npgsql e o meter de integrações existente quando emitido pelo componente. Views restringem as dimensões HTTP/DB/integrações; exemplares ficam desligados para não transportar atributos descartados. A coleta não assina o meter HTTP de cliente, evitando incluir o tráfego do próprio exporter. Métricas usam temporalidade delta, intervalo de 30 s e timeout de exportação de 3 s. Métricas de etapa/espera/falha de Saga pertencem às REQs 10-05/06/07.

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

Na próxima subida, conferir SHA/digest e os cinco nomes de serviço, executar um fluxo HTTP entre proprietários e consultar a mesma trace_id no destino, com ambiente/Pod/versionamento corretos e sem dados sensíveis. A confirmação de ingestão do Collector fica na REQ-10-01 e as evidências integradas da Saga na REQ-10-11. A REQ-10-03 cuidará da persistência e propagação do contexto original nas publicações SQS; esta tarefa não altera contratos, bancos, mensagens ou regras de negócio.

AuthFunction mantém sua instrumentação/sanitização e Collector da extensão, separados do EKS. EmailFunction e correlação de consumo/e-mail seguem no escopo próprio da REQ-10-04. Não se redirecionaram as Lambdas ao Collector EKS nem se modificaram seus recursos nesta tarefa.
