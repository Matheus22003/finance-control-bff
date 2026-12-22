# Importação de extratos e faturas em PDF

O cliente autenticado usa somente o BFF, em `/api/v1/finance/imports`. As respostas deste fluxo usam `Cache-Control: no-store`. O Finance Service faz a extração local, compara lançamentos e confirma o lote em seu próprio banco.

| Método e caminho relativo | Corpo | Resposta |
| --- | --- | --- |
| `POST /?kind=STATEMENT` ou `?kind=CARD_BILL` | Bytes do arquivo com `Content-Type: application/pdf` | `200` com rascunho ou importação já confirmada |
| `GET /{id}` | Vazio | `200` com o estado atual |
| `PUT /{id}/items/{itemId}` | `{ "reviewToken": "...", "entry": { ... } }` | `200` com conflitos recalculados |
| `POST /{id}/confirm` | `{ "choices": [{ "itemId": "...", "reviewToken": "...", "decision": "IMPORT" }] }` | `200` com recibo |

No upload, envie o corpo binário diretamente, sem barra final, formulário ou Base64. O limite inicial é 5 MiB, 20 páginas e até 500 itens. O parâmetro ISO `periodEnd=AAAA-MM-DD` é necessário para inferir o ano de linhas sem ano. Nesse caso, só são aceitas datas nos 62 dias até o fim do período.

O parser aceita data no início da linha, descrição e um valor em reais com vírgula decimal. Em extratos, a direção precisa estar expressa por +, −, C ou D. Em faturas, valor sem sinal é despesa e valor negativo é crédito. Linhas com saldo, total, limite e pagamento da fatura são descartadas. Colunas monetárias adicionais, PDF protegido, páginas escaneadas e layouts sem movimentos reconhecíveis ficam fora da cobertura. O aceite de cada layout bancário depende de validação com amostras.

O rascunho tem `id`, `documentKind`, `status` (`REVIEW` ou `CONFIRMED`), `expiresAt`, `unparsedRows`, `items` e `receipt`. Em revisão, informe quando `unparsedRows` for maior que zero e mostre os movimentos extraídos antes da confirmação. A contagem cobre linhas reconhecidas pelo início de data que o parser descartou por ambiguidade ou formato. O rascunho expira em 24 h. Depois de confirmado, a resposta contém o recibo e não conserva os itens pendentes.

Cada item tem `id`, `entry`, `reviewToken`, `matchCount` e até dez `matches`. Cada `entry` usa `kind` (`INCOME` ou `EXPENSE`), `transactionDate` (data ISO), `description`, `amountCents` (inteiro positivo) e `category` (código de categoria para despesa, inicialmente `OTHER`, ou `null` para receita). A edição envia a entrada completa.

Cada correspondência tem `id`, `source` (`EXISTING` ou `BATCH`), `entry` e `reason`:

- `SAME_DATE_AMOUNT_DESCRIPTION` indica mesma data, direção, valor e descrição normalizada.
- `SAME_DATE_AND_AMOUNT` indica mesma data, direção e valor, com descrição diferente.
- `NEAR_DATE_AMOUNT_DESCRIPTION` indica mesma descrição normalizada, direção e valor, com datas a até dois dias de distância.

Em cada conflito, a pessoa escolhe `IMPORT` ou `SKIP`. Envie uma escolha e o token de revisão de cada linha, inclusive das linhas sem conflito. O token é opaco. Quando uma edição ou o Finance Service alterar uma correspondência, preserve a escolha somente para os itens cujo token não mudou. Em caso de `409` com `code=IMPORT_REVIEW_CHANGED`, consulte o GET e reabra os `itemIds` afetados. Em caso de `LEDGER_BUSY`, tente confirmar de novo após alguns instantes. `404` indica importação indisponível, ausente ou expirada.

O recibo contém `confirmedAt`, `saved` (cada item com `itemId`, `transactionId` e `kind`) e `skippedCount`. Se a resposta do POST se perder, consulte o GET ou repita o mesmo POST. O servidor devolve o recibo existente e não repete a gravação. Um novo upload com a mesma extração e as mesmas opções devolve a importação anterior. `422` indica PDF ilegível, protegido, fora dos limites ou sem linhas reconhecidas. `429` indica fila ocupada ou limite de envios.

O PDF original e o texto bruto são descartados após a extração. O banco guarda somente o rascunho estruturado enquanto válido, o identificador de deduplicação e o recibo. Não anexe PDFs reais, cole valores, guarde mensagens de erro completas nem envie o conteúdo para telemetria. Para testes e capturas, use apenas dados fictícios.
