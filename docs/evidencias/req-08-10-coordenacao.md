# REQ-08-10 — Integração ao coordenador

Preparação local para subida/atualização/descarte coordenados, sem execução no ambiente.

As entradas deploy/destroy recebem expected_revision, operation_id, operation_step e environment_lock. A revisão deve corresponder ao SHA capturado pelo GitHub na branch do ambiente. O run-name permite correlação com a etapa exata. A chamada reutilizável de Infraestrutura está fixada no mesmo commit dos scripts/contratos.

Uma execução avulsa adquire a trava global e só libera seu próprio recibo após sucesso. Um filho do coordenador apenas verifica o recibo herdado; não libera a trava do pai. Falha/cancelamento preserva a trava para conferência do estado pelo operador. Não remover a trava enquanto houver jobs ou operações de recursos ativos.

O deploy mantém a prova de CI, imagem por digest, schema próprio quando aplicável e rollout. A validação de acesso sem mutação continua disponível sem adquirir trava. OS também cobre Compositor. O modo manual provision-resources usa a unidade Terraform própria, com plano salvo, aprovação, limite não destrutivo e gate de dados antes do workload.

Integrar Infraestrutura primeiro e este proprietário depois. Preservar o SHA referenciado ou atualizar os pins se o commit for reescrito. Bootstrap/IAM, configuração do GitHub App coordenador e registro das novas entradas na main precisam estar prontos antes da execução real. Planos e aprovações permanecem sob os workflows proprietários.

[Contrato, grafos, recuperação, configuração e limites](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/develop/operations/environment-cycle.md). O modo plan do coordenador é offline; run/resume operam o ambiente e exigem autorização. O teste integrado e a prova OIDC/IAM/App ficam para a próxima rodada de Hom. Nenhum código de aplicação ou SQL mudou nesta preparação.

Verificações locais: YAML/actionlint, sintaxe Bash e compatibilidade dos inputs/pins com os reutilizáveis. Serverless também executa a suíte completa de scripts/configuração. A suíte operacional e os testes Terraform simulados estão centralizados em Infraestrutura; consultar suas evidências da REQ-08-10 para resultados e contagens finais.

Revisão fixada de Infraestrutura: `323b16ce6f38fd887b4ac03371915ed783024504`.
