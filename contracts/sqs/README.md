# Contratos SQS de Pagamento

## Mensagens publicadas

| Tipo | Consumidor | Contrato | Exemplo |
| --- | --- | --- | --- |
| `QuoteIssued` | OS | [Esquema v1](v1/QuoteIssued.schema.json) | [JSON](v1/QuoteIssued.example.json) |
| `QuoteApproved` | OS | [Esquema v1](v1/QuoteApproved.schema.json) | [JSON](v1/QuoteApproved.example.json) |
| `QuoteRejected` | Catálogo e Estoque | [Esquema v1](v1/QuoteRejected.schema.json) | [JSON](v1/QuoteRejected.example.json) |
| `QuoteChangesRequested` | Catálogo e Estoque | [Esquema v1](v1/QuoteChangesRequested.schema.json) | [JSON](v1/QuoteChangesRequested.example.json) |
| `CompensateQuote` | Catálogo e Estoque | [Esquema v1](v1/CompensateQuote.schema.json) | [JSON](v1/CompensateQuote.example.json) |
| `PaymentConfirmed` | OS | [Esquema v1](v1/PaymentConfirmed.schema.json) | [JSON](v1/PaymentConfirmed.example.json) |

## Mensagens recebidas

- `GenerateQuote` de OS. [Esquema v1](https://github.com/pknfelps/GerenciamentoMecanicaOS/blob/develop/contracts/sqs/v1/GenerateQuote.schema.json)
- `ReservationCompleted` de Catálogo e Estoque. [Esquema v1](https://github.com/pknfelps/GerenciamentoMecanicaCatalogoEstoque/blob/develop/contracts/sqs/v1/ReservationCompleted.schema.json)

## Compatibilidade

Os contratos começam em `schema_version: 1`. O consumidor aceita a ausência de campos opcionais conhecidos e ignora campos adicionais desconhecidos. Campos obrigatórios mantêm o mesmo tipo e significado dentro da versão.

Para uma mudança incompatível, publique um novo esquema e implante primeiro o consumidor com leitores para as duas versões. Depois publique a nova versão no produtor, mantendo o leitor anterior durante a janela de retenção e redrive.

Se a versão for desconhecida, o leitor devolve um erro com `message_type` e `schema_version`. O consumidor deve registrar esses campos e deixar a mensagem seguir a política de retentativa e DLQ. O `message_id` do corpo permanece o mesmo em cada reenvio.
