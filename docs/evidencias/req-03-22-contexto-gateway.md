# REQ-03-22 — Contexto de usuário do Gateway

A implementação retira a validação JWT e a leitura de seu segredo do runtime. Usuário é autenticado pelo contexto X-Mecanica-User-Id/X-Mecanica-User-Role sobrescrito pelo Gateway/Authorizer, exclusivamente em HTTP no socket local 8080. UUID não vazio em formato D e papel reconhecido devem aparecer uma única vez. Header ausente/duplicado/inválido ou listener diferente não autentica; o papel válido ainda precisa da autorização da rota. Bearer sozinho não é identidade local.

O listener HTTP depende do ingresso restrito às interfaces /32 do NLB privado. HTTPS/8443 continua com ServiceAccount/TokenReview, audience e escopo por operação; headers de usuário forjados nesse canal não concedem privilégio. O Compositor compartilha o handler de OS e é chamador das quatro APIs. Os clientes internos continuam usando somente o token projetado do destinatário. Auth/Authorizer continuam emitindo/validando JWT no Gateway.

Atendimento/OS/Catálogo leem somente a própria credencial PostgreSQL; Pagamento preserva seus acessos a DynamoDB e Secrets Mercado Pago. Compositor deixa de depender de Secrets Manager/JWT. Overlays Hom/Prd não fornecem referências/configurações JWT. O contrato externo continua declarando Bearer para os clientes do Gateway. Os exemplos dos READMEs simulam o contexto apenas em loopback isolado na porta 8080; não expor esse listener diretamente.

## Validação local

362 testes com Saga/WireMock (355 também aprovados no perfil padrão), 86,95% de cobertura; dois testes Python e ensaio real de leitura em loopback:8080 aprovados. Zero falhas ou ignorados; suites completas sem filtro. Os testes modelam o socket que TestServer não fornece e incluem ausência/duplicação/inconsistência, listener errado, HTTPS e papéis. As fixtures TokenReview enviam também contexto forjado em HTTPS e conservam a matriz de acesso por ServiceAccount. Não foram removidas asserções de negócio nem adicionados skips para contornar falhas.

A imagem de cada componente passou no Docker build local. OpenAPI e rotas públicas foram gerados/conferidos; overlays Hom/Prd renderizados sem JWT. O ensaio local de Pagamento consulta uma fixture de orçamento; não emite cobrança/QR. Logs/TRX/cobertura estão no diretório req0322-implementation da sessão. O resumo consolidado usa 1.038 testes dos cinco componentes, 205 operacionais, seis Terraform e dois Python (1.251 testes), sem duplicar a suíte padrão de Pagamento ou o Compositor.

## Integração e aceite

[Contrato completo, origem confiável, IAM, reprodução, resultados e matriz de Hom](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/702db513793811b73702f173c5f650c3ab7b159f/docs/evidencias/req-03-22-contexto-gateway.md). Referência imutável local de Infraestrutura: `702db513793811b73702f173c5f650c3ab7b159f`, disponível no GitHub após sua publicação.

Integrar Infraestrutura e os quatro serviços (OS inclui Compositor), sem alterar os pins/interfaces existentes dos reutilizáveis. Na próxima subida autorizada, revisar/aplicar a base com as reduções de permissão e implantar os cinco componentes. Imagens antigas exigem os overlays/IAM JWT anteriores, portanto rollback precisa ser coordenado e revisado; não restaurar chaves automaticamente. O primeiro aceite da REQ-03-22 continua aberto até repetir a matriz de origem/listeners no ambiente. A documentação histórica não representa deploy desta revisão.

Um commit por REQ/repositório, sem push/PR/deploy nesta atividade. Próxima validação integrada: encerrar o aceite da REQ-03-22 e seguir com o ciclo da REQ-08-12 em Hom autorizado.
