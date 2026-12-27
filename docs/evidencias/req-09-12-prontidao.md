# REQ-09-12 — preparação dos gates de prontidão

Preparação local em 27/12/2026, na branch `feature/req-09-12-verificacoes-prontidao`. O reutilizavel verifica as filas/tabelas do proprietario antes de aplicar o workload. Atendimento, OS e Catalogo produzem um recibo do Job de schema concluido, com hash do SQL e vinculo ao alvo de inicializacao do RDS, antes de remover os recursos temporarios. OS e Compositor mantem pipelines, roles e namespaces distintos. Destroy fixa a mesma revisao para remover tambem o recibo proprio, quando existir.

Infraestrutura fixada em `b118a5024d2414499f917d911e09ce181565ad4b`. **Publicar/integrar Infraestrutura e confirmar esse SHA no remoto antes deste PR.** Se o merge reescrever o commit, atualizar os pins para a revisão publicada resultante. Bootstrap/base atualizados precisam ser aplicados na próxima rodada autorizada de Hom antes de utilizar as novas leituras/gates.

O leitor consolidado distingue base, dados, aplicações e entrada pública. Ele recebe revisões completas, hashes de schemas, imagens por digest e versões Lambda esperadas. Falha de consulta, resposta incompleta ou dependência incompatível impede o avanço. O leitor não inicializa bancos, envia mensagens nem gera pagamentos.

[Roteiro e contratos](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/b118a5024d2414499f917d911e09ce181565ad4b/operations/readiness.md) · [Evidências locais](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/b118a5024d2414499f917d911e09ce181565ad4b/docs/evidencias/req-09-12.md).

As verificações completas locais e o lint estão registrados em Infraestrutura. Código .NET e SQLs dos schemas/carga não foram alterados. A prova OIDC/IAM e os aceites integrados permanecem para o próximo provisionamento de Hom. Nenhum deploy, apply, destroy, dispatch, tag ou PR foi executado nesta preparação.
