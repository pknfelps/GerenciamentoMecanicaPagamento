# REQ-06-08 — Cobertura preservada de Pagamento

SHA efetivamente testado pela CI: `946cca5d06ba5d97238c7b12bf248737d4efccfb`. Candidato conferido nesta preparação: `fb59f65b86a895d598a8dba8ace26c54dc85dae6`. São revisões distintas: a comparação Git confirmou igualdade de todos os arquivos de produção, testes, projetos/dependências, filtros e demais entradas rastreadas, com exceção dos caminhos explicitamente fora da coleta listados no manifesto. As diferenças atuais são somente o pin de deploy/validação de acesso da REQ-09-02 e sua documentação; não foi alegada igualdade da árvore Git inteira.

## Resultados individuais

| Componente | Testes aprovados | Linhas Cobertura | Cobertura |
| --- | ---: | ---: | ---: |
| Pagamento | 355 | 3164/3639 | 86.95% |

Todos os contadores TRX das suítes preservadas têm total = executados = aprovados, zero falhos/ignorados. O limite é conferido por inteiros: linhas cobertas × 5 ≥ executáveis × 4. Não há média entre serviços.

## Fonte e integridade

[CI/artefato original](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/actions/runs/52307287075/artifacts/18054917107), run `52307287075`, tentativa 1, artifact ID `18054917107`, arquivo `coverage-946cca5d06ba5d97238c7b12bf248737d4efccfb`. SHA-256 do ZIP original `65485b5137a8deab835b949b6a8cc08fc4ece49a98f9dffddc541cdcf2203ef9`. Arquivo já preservado na auditoria anterior e revalidado localmente; nenhuma CI foi consultada/acompanhada ou disparada nesta preparação.

O novo pacote conserva o ZIP original em `source-artifact/coverage.zip` e os XMLs/TRX/resumo padrão byte a byte. Acrescenta filtro versionado correspondente, prova dos inputs Git e proveniência distinta de teste/candidato. `SHA256SUMS` cobre todos os arquivos. Os pacotes de 27/12 e os registros `req-06-08-cobertura-local.md/json` permanecem históricos e intactos. Perfis suplementares antigos não foram apresentados como teste atual; este pacote usa a suíte padrão da CI e, em OS, seu complemento original do Compositor.

## Pacote preparado

`coverage-pagamento-946cca5d06ba5d97238c7b12bf248737d4efccfb.zip` — 430689 bytes, SHA-256 `6dda63ac7e9121721d2e05bbb670e7847b9786ef5904d5dde91336e9a2279ede`. Cópias em `artifacts/req-06-08/release-assets/` deste serviço e de Infraestrutura, ignoradas pelo Git. Nenhuma URL de release inexistente foi criada.

## Limites e próximos passos

Não houve nova execução de aplicação/CI, publicação, tag/release, cobrança ou alteração de Hom. A conferência local compreende hashes/ZIPs, TRX estritos, assemblies, mínimo individual, derivação Compositor, equivalência dos inputs e testes do verificador. Os relatórios são de execução anterior já aprovada; a documentação posterior não muda o SHA testado. Mudanças futuras nos inputs da cobertura exigem reavaliar/recolher localmente; a nova prova remota fica dispensada conforme orientação do usuário.

Revisar/integrar a documentação, aprovar a seleção final e só depois anexar os ZIPs/sidecars às releases quando autorizado. Confirmar URLs existentes no README antes de encerrar os critérios de publicação. Não é necessário subir Hom para este fechamento.

## Verificações locais desta atualização

**16 testes aprovados**, zero falhos/ignorados: dez cenários de integridade dos pacotes e seis testes do verificador de cobertura. Os negativos rejeitaram hashes/bytes alterados, SHA divergente, mistura de assembly, caminho de escape, alteração do manifesto de inputs, falha/ignorados no TRX e cobertura nativa insuficiente. Conferidos 149 caminhos relativos, cópias dos quatro pacotes nos proprietários, determinismo para as mesmas entradas e preservação byte a byte dos quatro ZIPs históricos e snapshots centrais. Os XMLs/TRX originais da CI não foram reescritos. `git diff --check` aprovado; alterações restritas a Markdown/JSON. Docker respondeu, mas não foi necessária nova suíte/container: os relatórios existentes já aprovados têm inputs correspondentes, e esta mudança é documental/empacotamento.
