# REQ-08-12 — Evidências de entrega de Pagamento

[Manifesto local](req-08-12-ciclo-entrega.json) · [Cobertura e proveniência](req-06-08-cobertura-atual.md) · [Relatório central base integrado](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/1dabf4a84b22e2a8fd51d4f70bc10448e08fdc01/docs/evidencias/req-06-08.md). [Relatório final do ciclo por commit](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/152c4faa58f69d7be21559b6a168848a7f6d51fc/docs/evidencias/req-08-12.md). O commit está preparado localmente; o link ficará acessível após push e deve ser integrado antes da publicação.

## Deploy efetivamente avaliado em Hom

| Componente | Commit implantado | Digest | Deployment / execução |
| --- | --- | --- | --- |
| pagamento | `fb59f65b86a895d598a8dba8ace26c54dc85dae6` | `sha256:73dbfbbff530685fbbfb7467d3d3a8a31f02ff5c388ab122927b5872cecffba6` | [pagamento/pagamento](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/52601660520/attempts/1) |

O manifesto registra os links reais de CI, commit testado e artefato de cobertura do recibo de cada deploy. O pacote de cobertura separado usa a fonte já conferida na REQ-06-08: `946cca5d06ba5d97238c7b12bf248737d4efccfb`. Em Pagamento a CI citada pelo último deploy é posterior à CI preservada no pacote de cobertura; os dois SHAs e as métricas permanecem separados. Não se declara que são a mesma execução.

BDD integrado [52976524093](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/actions/runs/52976524093): **2/2 aprovados**, com Mercado Pago simulado. Pagamento foi restaurado para Staging ao final; sua revisão de Deployment mudou de 3 para 4, mantendo a imagem do rollout. O ambiente foi descartado posteriormente. Estes são resultados anteriores, sem nova execução ou cobrança nesta preparação.

Candidato integrado antes desta alteração documental: `7f355d40e7afdf0f3576fddab742a13fffe2daf8`. Os inputs de cobertura continuam equivalentes; as diferenças adicionais desde o candidato da REQ-06-08 são README/docs, listadas no manifesto. O SHA da futura tag permanece **a selecionar**, sem confundir candidato com revisão implantada. Nova validação remota que exigisse subir Hom está formalmente dispensada pelo usuário; testes locais por alteração de código continuam pertinentes.

## Anexos locais e publicação

| Arquivo | SHA-256 | Diretório |
| --- | --- | --- |
| `evidence-pagamento-hom-2026-12-31.zip` | `f995df9ba8901d36f23b8552d80edd06cd7d50ea5b8de2f8a436f00922fecd30` | `artifacts/req-08-12/release-assets/` |
| `coverage-pagamento-946cca5d06ba5d97238c7b12bf248737d4efccfb.zip` | `6dda63ac7e9121721d2e05bbb670e7847b9786ef5904d5dde91336e9a2279ede` | `artifacts/req-06-08/release-assets/` |

Cópias locais no proprietário e em Infraestrutura; cada ZIP tem sidecar `.sha256`. Binários ignorados pelo Git. O pacote de entrega conserva recibos originais de deploy com hashes/origem; o de cobertura conserva os relatórios/TRXs e sua proveniência. As URLs de Actions são históricas e os artefatos podem expirar; os ZIPs locais preservam seus bytes.

Próxima etapa: integrar documentação, aprovar versão/SHAs, criar tags/releases **somente quando autorizado**, anexar os dois ZIPs e sidecars e preencher URLs reais no manifesto/README. Release e downloads estão `null`; não há link fictício nem publicação realizada. O relatório e anexo centrais de Infraestrutura devem ser vinculados pela URL imutável da publicação. O README aponta para esta preparação enquanto isso.
