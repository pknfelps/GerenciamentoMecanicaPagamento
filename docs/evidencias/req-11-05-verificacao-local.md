# Verificação local de Pagamento — REQ-11-05

[README](../../README.md) · [Tarefa no Notion](https://app.notion.com/p/42490f7d0db681fdaab2fc3f95f0dcf4)

Rodada de **16/12/2026**, no checkout principal. Base de Pagamento `4afd8d2dd2789445877f4a815099574d881b4974`, branch `feature/req-11-documentar-pagamento`; Infraestrutura partiu de `89ac6be7aa8e2ab5b0879ac2eb2869c9be5e7532`, branch `fix/req-11-atualizar-simulador-mercado-pago`. O registro abrange as correções e a documentação deste commit, sem publicação de release ou deploy AWS.

## Ambiente e escopo

Windows, SDK .NET 10.0.301, runtime local .NET 10.0.9, `dotnet-coverage` 18.8.0, Docker engine 29.6.1. Persistência por DynamoDB Local **3.3.2**; o perfil integrado cria também PostgreSQL **16.15**. Os testes incluem `SagaIntegration=true` e `BddMercadoPago=true`, sem filtro de casos, com OS/Catálogo e Estoque/Infraestrutura lado a lado.

O perfil SQS central foi preparado com `--include-email --smoke`. O smoke aprovou envio/recebimento/confirmação, DLQ após cinco recebimentos e redrive. Cada repetição completa recebeu um perfil novo, sem outros consumidores. O emulador manteve validação TLS e credenciais/CA temporárias da conta local `000000000000`; não houve uso da conta AWS do projeto ou do provedor financeiro real.

Revisões locais dos serviços irmãos: OS `710719bf4f9aa6a1cef27e60f71cf5695f665416` e Catálogo e Estoque `425e12eecc301121a04dfda10b770156b3485c41`. Na Saga, seus componentes e bancos são reais; Atendimento e o provedor são simulados. O teste WireMock exercita o adaptador real com HTTP/Secrets de teste. SMTP/handler da EmailFunction não fazem parte dessa suíte.

## Resultados finais

| Verificação | Resultado |
| --- | --- |
| Build Release com os dois perfis | Aprovado, zero erros e avisos na execução final. |
| Solução completa, sem filtro de testes | **280 executados/aprovados, zero falhos e zero ignorados**. Inclui persistência, consumidor/outbox SQS, Saga integrada e WireMock. |
| Cobertura de produção | **2.627/3.086 linhas, 85,13%**, somente `GerenciamentoMecanicaPagamento`, pelo filtro versionado. |
| Ensaio `python local/verify.py` | Probes startup/live/ready: **200/Healthy**; consulta financeira Customer: **200**, versão 1, total 20/BRL; sem Bearer: **401**. |
| Modo `--serve` e consulta PowerShell do README | HTTP **200**, `Cache-Control: no-store`, versão 1/total 20/BRL. Ctrl+C encerrou host/referências/container e removeu os arquivos temporários; a limpeza foi conferida. |
| OpenAPI público | Geração **3.0**, quatro paths, sem saúde/interno. SHA-256 `791d078b7eca6a190c5628461c4a033d709950f5ae05c0e9d01277ea708d9694`. |
| Kubernetes | Overlays Hom/Prd renderizados por `kubectl kustomize`, sem aplicação. |
| Auditoria NuGet do projeto principal | Nenhum pacote vulnerável informado após a atualização descrita abaixo; relatório preservado. Não é auditoria da máquina/runtime ou dos serviços irmãos. |

O ensaio usa o host real de Pagamento com DynamoDB real em container novo, cinco tabelas/três índices e proposta inserida como fixture de leitura. OS/Atendimento são referências HTTPS locais com CA temporária, sem desativar TLS; titularidade/cadastro são simulados. A consulta não emite proposta/cobrança pela coreografia e não confirma um pagamento real. A configuração AWS/runtime/provedor herdada é removida no subprocesso antes da configuração local.

## Falhas encontradas e correções

A primeira execução dos perfis ampliados teve **273 aprovados e sete falhos**, zero ignorados; foi preservada. O simulador de Mercado Pago assinava `data.id` em maiúsculas, divergindo da regra já usada pelo receptor. A fixture da Saga publicava apenas uma linha global da outbox, sem destinatário/rota para `SendEmail`; os avisos operacionais passaram a concorrer com os comandos esperados e causaram falhas subsequentes entre cenários.

Correções aplicadas:

- **Infraestrutura:** normalização em minúsculas somente do ID no manifesto HMAC do webhook sintético; URL e corpo preservam o ID original. O receptor de produção não foi relaxado, e nenhum diagnóstico de assinatura foi exposto em cabeçalho.
- **Fixture integrada de Pagamento:** referência de cliente com nome/e-mail fictícios, fila operacional e rotas completas; publicação das mensagens devidas e conferência do estado do comando esperado, além da publicação/recebimento dos avisos operacionais. As asserções de negócio e idempotência da Saga foram mantidas; não houve purge entre cenários para ocultar mensagens.
- **Dependência de Pagamento:** `Microsoft.Bcl.Cryptography` fixado em **10.0.16**, corrigindo o NU1903 transitivo da versão 10.0.2. A versão corrigida foi confirmada pela [API do advisory oficial](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) e pelo feed NuGet. Não foram suprimidos avisos/auditoria. Isso não certifica o runtime local 10.0.9 nem a imagem da futura entrega.

Antes da atualização do pacote, a repetição já aprovou os 280 casos. Após a atualização, build, consulta local, OpenAPI e **todos os 280 testes** foram novamente aprovados com filas novas. As três execuções têm diretórios separados; a contagem final não soma repetições.

## Comandos e artefatos

Na raiz de Infraestrutura, antes dos consumidores:

```powershell
python local/saga/sqs.py up --include-email --smoke
```

Na raiz de Pagamento:

```powershell
$env:SAGA_SQS_TEST_MANIFEST = (Resolve-Path ../GerenciamentoMecanicaInfraestrutura/.aws-emulator/saga/endpoints.json).Path
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release -p:SagaIntegration=true -p:BddMercadoPago=true
dotnet-coverage collect 'dotnet test GerenciamentoMecanicaPagamento.slnx -c Release -p:SagaIntegration=true -p:BddMercadoPago=true --no-build --no-restore --logger trx --results-directory artifacts/req-11-05/final/test-results' --settings coverage.config.xml --output artifacts/req-11-05/final/pagamento.cobertura.xml --output-format cobertura
python local/verify.py
```

Ao terminar, na raiz de Infraestrutura: `python local/saga/sqs.py down`. Os containers de teste foram encerrados pelo Testcontainers e o ensaio removeu seu DynamoDB próprio. Ao final não havia containers ativos nem manifesto SQS remanescente; o Docker Desktop permaneceu disponível.

| Saída local, ignorada pelo Git | Uso |
| --- | --- |
| `artifacts/req-11-05/test-results/`, `tests-coverage.log`, `pagamento.cobertura.xml` | Primeira execução falha, preservada. |
| `artifacts/req-11-05/attempt2/` | Repetição aprovada após as correções das fixtures. |
| `artifacts/req-11-05/final/` | TRX dos 280 casos, log, Cobertura XML e `verification.json` com perfis, contagens, hashes de fontes e contrato da execução após o pacote corrigido. |
| `artifacts/local-payment/` | Relatório de probes/consulta/limpeza e log do host do ensaio. Tokens/chaves/CA ficam temporários fora do Git. |
| `artifacts/req-11-05/manual-query.json` | Status HTTP, Cache-Control e valores da chamada PowerShell, sem token. |
| `artifacts/req-11-05/openapi/`, `kubernetes-hom.yaml`, `kubernetes-prd.yaml` | Contrato gerado e manifestos renderizados. |
| `artifacts/req-11-05/package-audit.json`, `build-final.log` | Auditoria do grafo de Pagamento e build final sem avisos/erros. |
| `Infraestrutura/artifacts/req-11-05/` | Smoke/preparo/encerramento do SQS e resultado da suíte BDD central. |

Imagem DynamoDB Local: `sha256:6ada631ec7aa5fc83446855eb17233e3dad184fec47477e8140c6c569cfe0c86`. Emulador SQS final: `sha256:08b105d954ffe73db062ab172d4a8a84ff70606d69e0618ce81730f8ce6fe42f`. O inicializador reconstrói a imagem LTS do emulador; as imagens das repetições anteriores também ficam identificadas nos logs da rodada.

## Aceites que permanecem pendentes

A suíte BDD central de Infraestrutura teve **12 aprovados e dois ignorados** por ausência de `BDD_GATEWAY_URL`: aprovação/pagamento/entrega e recusa definitiva pelo Gateway real. Esses dois casos exigem Hom e **não estão aprovados**; os 12 locais não são apresentados como aceite da suíte completa central. Esse resultado é separado dos 280 casos completos de Pagamento, que não tiveram ignorados.

Faltam cenários BDD pelo Gateway, identidade/ingresso reais, release com relatórios/OpenAPI preservados e deploy Hom da versão com SHA/digest/execução/rollout. A correção de um pacote não certifica a segurança de todos os runtimes/imagens do ambiente. Postman/Swagger seguem REQ-11-09/REQ-11-10. A REQ-11-05 permanece **em revisão**, sem declarar conclusão integral ou aceite desses itens.

Não houve push, PR, acompanhamento de CI ou operação AWS. Próxima tarefa executável localmente: REQ-11-07, índice de contratos SQS, cujas dependências REQ-11-06 e REQ-03-01 estão concluídas.

## Revisão do PR #19 — 20/12/2026

O [Quality Gate do PR #19](https://sonarcloud.io/dashboard?id=pknfelps_GerenciamentoMecanicaPagamento&pullRequest=19) reportou cobertura de código novo de 0% e classificação B de segurança. A análise classificou o ensaio Python, anteriormente em `local/verify.py`, como código de produção sem relatório de cobertura Python. As anotações apontaram também método de logging vazio, complexidade de `main`, HTTP e repetição de literal.

O ensaio foi movido para `tests/GerenciamentoMecanicaPagamento.Tests/LocalVerification/verify.py`, reconhecido pelo MSBuild como item do projeto com `IsTestProject=true`. Foram extraídas as etapas de preparação, execução, consulta e limpeza, com fechamento em ordem inversa, literal único do nome do relatório e validação estrita do endpoint Docker em 127.0.0.1 e porta válida. As referências continuam em HTTPS com CA temporária. A configuração e os limites do Quality Gate foram preservados.

Validações no checkout do PR (base `645c9c4`, com a correção local):

| Verificação | Resultado |
| --- | --- |
| Build Release com `SagaIntegration=true` e `BddMercadoPago=true` | Aprovado, zero erros e avisos. |
| Suíte .NET completa, sem filtros, com ambos os perfis | **280 aprovados, zero falhos e zero ignorados**. |
| Cobertura de produção | **2.627/3.086 linhas, 85,13%**. |
| Testes Python de validação do endpoint | **2 aprovados**, nove mapeamentos exercitados. |
| Ensaio financeiro no caminho atualizado | Probes startup/live/ready **200/Healthy**, consulta Customer **200**, sem Bearer **401**, versão 1, total 20 BRL. Limpeza de host, referências, container e arquivos temporários confirmada. |
| Perfil SQS local | Smoke de filas, DLQ e redrive aprovado. Recursos locais encerrados após os testes. |

Os comandos atualizados para o ensaio e os testes Python constam no README. A cobertura e o TRX foram preservados em `artifacts/pr-19/`, e o relatório do ensaio em `artifacts/local-payment/`, ambos ignorados pelo Git. O resultado do novo Quality Gate depende da análise do commit publicado. Os aceites de Hom e release permanecem pendentes.
