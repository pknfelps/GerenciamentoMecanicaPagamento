# REQ-09-02 — modo manual de validação dos namespaces

Preparação local em 27/12/2026, para revisão e integração em `develop`. Componentes deste repositório: `pagamento`.

O workflow de deploy passa a oferecer `operation: deploy` (padrão) e `operation: validate-access`. A validação aceita somente disparo manual em `develop`, Environment `hom`, e usa a mesma role real do componente. No repositório OS, `Deploy OS` e `Deploy Compositor` continuam separados, com `AWS_ROLE_ARN` e `COMPOSITOR_AWS_ROLE_ARN` respectivamente.

Os chamadores fixam Infraestrutura em [`7a41ad94b9e6273ad3822dc07ba274074f63040b`](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/commit/7a41ad94b9e6273ad3822dc07ba274074f63040b). **Publicar/integrar Infraestrutura e confirmar esse SHA no remoto antes de integrar este chamador.** Se a integração alterar o SHA, atualizar o pin para o commit publicado que contenha o novo input e o verificador.

O reutilizável confirma a identidade STS e a fronteira do cluster; exige sucesso de criação de ConfigMap com `dryRun=All` no namespace próprio e Forbidden de autorização nos outros quatro. Verifica ausência antes/depois da prova positiva. O modo não executa build/publicação, inicialização de banco, apply, rollout nem destroy; não gera cobrança e não precisa de tag. Nenhuma policy IAM/RBAC foi ampliada.

Na próxima rodada autorizada de Hom, selecionar o workflow existente, branch `develop`, `environment: hom` e `operation: validate-access`. O recibo `environment_lock` não é necessário nesse modo. Resultado e revisões ficam no artefato `namespace-access-<namespace>-hom-<sha>-<attempt>`, arquivo `service-access.json`; falha de rede/autenticação não equivale à negação de autorização. Token e headers não são registrados.

[Roteiro completo de integração e execução](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/7a41ad94b9e6273ad3822dc07ba274074f63040b/operations/service-access.md) · [Evidências locais](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/7a41ad94b9e6273ad3822dc07ba274074f63040b/docs/evidencias/req-09-02-workflows.md).

Verificações locais: lint dos cinco chamadores, compatibilidade de inputs com o reutilizável fixado, defaults/modos, proprietário/namespace/role, nomes e fila de OS/Compositor; suíte operacional completa de Infraestrutura com **150 testes aprovados**, incluindo 11 regressões novas; **12 testes de bootstrap e 5 da base aprovados**, com providers simulados. O actionlint 1.7.12 exige somente as exceções oficiais documentadas no roteiro (`job.workflow_*` e `queue` já existente em OS). Código da aplicação e testes .NET não foram alterados nesta tarefa.

**Aceite real pendente:** executar as cinco roles na próxima subida de Hom e registrar cinco provas positivas e vinte negativas. Nenhum workflow foi disparado nesta preparação, nenhum deploy/apply/destroy foi executado e nenhum PR foi aberto automaticamente.
