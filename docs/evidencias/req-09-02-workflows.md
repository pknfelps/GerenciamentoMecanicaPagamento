# REQ-09-02 — modo manual de validação dos namespaces

Preparação local em 27/12/2026, para revisão e integração em `develop`. Componentes deste repositório: `pagamento`.

O workflow de deploy passa a oferecer `operation: deploy` (padrão) e `operation: validate-access`. A validação aceita somente disparo manual em `develop`, Environment `hom`, e usa a mesma role real do componente. No repositório OS, `Deploy OS` e `Deploy Compositor` continuam separados, com `AWS_ROLE_ARN` e `COMPOSITOR_AWS_ROLE_ARN` respectivamente.

O job de deploy dos chamadores fixa `reusable-service-deploy.yml` em [`7c6d6fed721bf51b51b0d9d8376f2b8d99da0744`](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/commit/7c6d6fed721bf51b51b0d9d8376f2b8d99da0744), revisão já publicada na `develop` de Infraestrutura com o parser corrigido do `403/Forbidden`. O checkout das ferramentas usa `job.workflow_sha` e passa a carregar essa correção.

O reutilizável confirma a identidade STS e a fronteira do cluster; exige sucesso de criação de ConfigMap com `dryRun=All` no namespace próprio e Forbidden de autorização nos outros quatro. Verifica ausência antes/depois da prova positiva. O modo não executa build/publicação, inicialização de banco, apply, rollout nem destroy; não gera cobrança e não precisa de tag. Nenhuma policy IAM/RBAC foi ampliada.

Na próxima rodada autorizada de Hom, selecionar o workflow existente, branch `develop`, `environment: hom` e `operation: validate-access`. O recibo `environment_lock` não é necessário nesse modo. Resultado e revisões ficam no artefato `namespace-access-<namespace>-hom-<sha>-<attempt>`, arquivo `service-access.json`; falha de rede/autenticação não equivale à negação de autorização. Token e headers não são registrados.

[Roteiro completo de integração e execução](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/7c6d6fed721bf51b51b0d9d8376f2b8d99da0744/operations/service-access.md) · [Evidências locais](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/7c6d6fed721bf51b51b0d9d8376f2b8d99da0744/docs/evidencias/req-09-02-workflows.md).

Verificações locais: lint dos cinco chamadores, compatibilidade de inputs com o reutilizável fixado, defaults/modos, proprietário/namespace/role, nomes e fila de OS/Compositor; suíte operacional completa de Infraestrutura com **150 testes aprovados**, incluindo 11 regressões novas; **12 testes de bootstrap e 5 da base aprovados**, com providers simulados. O actionlint 1.7.12 exige somente as exceções oficiais documentadas no roteiro (`job.workflow_*` e `queue` já existente em OS). Código da aplicação e testes .NET não foram alterados nesta tarefa.

**Aceite real pendente:** executar as cinco roles na próxima subida de Hom e registrar cinco provas positivas e vinte negativas. Nenhum workflow foi disparado nesta preparação, nenhum deploy/apply/destroy foi executado e nenhum PR foi aberto automaticamente.

## Atualização do pin do verificador — 28/12/2026

As referências de `reusable-service-deploy.yml` foram atualizadas para o SHA publicado `7c6d6fed721bf51b51b0d9d8376f2b8d99da0744`. Essa revisão aceita o `Forbidden` de criação sem nome, preservando os demais campos de autorização e a prova própria estrita. Os inputs, modos, permissões, namespaces e variáveis das roles dos chamadores foram preservados.

Os resultados locais da correção do parser (211 testes operacionais aprovados, incluindo Collector real em Docker) estão registrados na [evidência de Infraestrutura](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/7c6d6fed721bf51b51b0d9d8376f2b8d99da0744/docs/evidencias/req-09-02-workflows.md). O aceite OIDC das vinte negativas reais continua pendente da integração destes pins e de nova execução autorizada. Nenhum workflow foi redisparado e nenhum PR foi aberto nesta atualização.

Validação desta atualização: lint dos cinco chamadores aprovado, compatibilidade de inputs/roles/modos e diferença restrita ao SHA conferidas, 17 testes locais completos de acesso/workflow aprovados sem falhas, erros ou ignorados e git diff/check sem problemas. O parser e seus testes no SHA publicado são idênticos aos da correção previamente validada com 211 testes; essa suíte completa não foi repetida por uma troca de pin/documentação.
