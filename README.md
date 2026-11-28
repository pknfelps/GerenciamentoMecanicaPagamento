# Pagamento

Orçamentos, cobranças e pagamentos da oficina. A solução GerenciamentoMecanicaPagamento.slnx contém a base executável .NET 10 da Fase 4.

## Projetos

- `src/GerenciamentoMecanicaPagamento` — Orçamentos, cobranças e pagamentos da oficina.

## Build e execução local

Com o SDK do .NET 10 instalado, compile a solução a partir da raiz do repositório.

```bash
dotnet build GerenciamentoMecanicaPagamento.slnx -c Release
```

Execute o serviço e consulte `GET /health/live` para conferir se o processo está rodando.

```bash
dotnet run --project src/GerenciamentoMecanicaPagamento --no-launch-profile -- --urls http://127.0.0.1:8080
```
