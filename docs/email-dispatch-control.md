# Controle persistente de envio de e-mail

Contrato operacional v1 para uma única réplica BFF. O banco permanece conectado.
A barreira limita claims e envios; não impede cadastro, gravações de negócio,
push ou outros escritores. O freeze de migração deve conter esses caminhos também.

## Configuração e sinal

- `EmailDispatch:ControlPath`, padrão `/run/finance-control-email/control.json`.
  Montar o **diretório** persistente como somente leitura. O operador escreve no
  host usando arquivo temporário, fsync, rename atômico e fsync do diretório.
  Não montar somente o arquivo: um bind do inode antigo não acompanha rename.
- `EmailDispatch:JournalPath`, padrão `/var/lib/finance-control-email`.
  Diretório previamente criado, persistente, exclusivo e gravável pelo UID da
  imagem. O BFF não cria um diretório efêmero como fallback.
- JSON estrito, somente `{"state":"Paused","generation":"UUID"}` ou
  `{"state":"Running","generation":"UUID"}`. UUID não nulo em formato D;
  gerar uma nova geração para cada solicitação. Ausente, ilegível ou inválido
  recusa admissões. Não existe configuração que dispense a barreira em produção.
- `EmailOutboxWorker:Enabled=false` continua sendo um controle de registro no
  startup. A proteção efetiva fica dentro de `ProcessNextAsync` e do decorador
  `ControlledEmailSender`, mesmo quando o hosted worker não foi registrado.

## Observação e drenagem

`GET /internal/operations/email-dispatch` retorna `state`, `requestedState`,
`generation`, `inFlight`, `unresolved`, `instanceId`, `fault` e `Cache-Control:
no-store`. Somente o peer de socket loopback é aceito, antes de forwarded headers
e redirecionamento HTTPS. Demais peers e métodos recebem 404. Não existe rota de
mutação pela rede; não expor o prefixo interno no proxy ou no OpenAPI. O proxy
deve ficar em outro namespace de rede: um proxy no próprio loopback do BFF
precisaria bloquear essa rota explicitamente.

1. Persistir `Paused` e observar a mesma `generation` em todas as instâncias
   esperadas (nesta versão deve existir exatamente uma).
2. `Pausing` impede novas admissões e aguarda as já admitidas. Um claim admitido
   antes da pausa pode terminar sua atualização de banco. O decorador impede um
   novo envio mesmo quando o claim aconteceu antes da pausa.
3. `Paused` só é qualificado com `requestedState=Paused`, geração correspondente,
   `inFlight=0`, `unresolved=0`, `fault=null`. A ausência de sinal pode mostrar
   estado efetivo Paused, mas `requestedState=Invalid`; isso **não** qualifica o gate.
4. Reconciliar o delta ocorrido durante Pausing; capturar baseline integral da
   fila somente após Paused. A partir daí, exigir invariância após restart e
   recriação com os mesmos mounts e sinal. O sinal permanece até abertura explícita.
5. Para reabrir, conferir reconciliação, fila, provedor e destino único de
   escritas; persistir uma nova geração Running e verificar Running sem fault
   ou unresolved. Mudar o sinal nunca limpa o journal.

## Resultado incerto e recuperação

Antes de claim ou entrega, a admissão é registrada e fsyncada em
`dispatch-journal.json`; o arquivo fica com lock exclusivo durante a vida do
controlador. A criação também fsynca o diretório em Linux. O journal contém apenas
identificadores de operação, tipo, geração e referência da outbox, sem destinatário,
corpo, token ou credencial. Outro processo usando o mesmo journal falha fechado.

Uma operação só sai do journal depois de resultado conhecido. Para a outbox,
isso inclui gravar o resultado no banco; aceite do provedor seguido de falha no
banco permanece incerto. HTTP 408/5xx, timeout, desconexão e cancelamento durante
envio são conservadoramente incertos. HTTP 4xx exceto 408 e rejeições explícitas
SMTP permitem o tratamento de rejeição/retry já existente. Uma falha SMTP após
aceite também permanece incerta se não for uma rejeição explícita.

Operações abandonadas, journal vazio/corrompido, falha de persistência ou lock
indisponível bloqueiam o consumo. Após restart, entradas sobreviventes são
`unresolved`, nunca reaproveitadas como novas tentativas por expiração de lease.
Não há liberação automática nem endpoint que apague entradas. A recuperação exige
janela contida com BFF parado, cópia privada do journal, inspeção de cada referência
no banco e consulta ao provedor. Uma entrega direta incerta pode exigir correlação
privada nos registros do provedor, pois o journal não guarda dados pessoais.
O operador deve registrar evidência e reconciliar somente entradas resolvidas,
preservando as demais. Até existir essa prova, manter Pausing/NO-GO; não apagar o
arquivo nem montar volume novo para contornar a pendência. Corrupção exige
reconciliação de toda a janela, não reconstrução automática com journal vazio.

Recuperação de senha e troca de e-mail recebem ProblemDetails 503 durante a
contenção. A recuperação de senha é rejeitada uniformemente antes da consulta
da conta. Notificações que capturam a falha não conseguem chamar o provedor.
Cadastro/reenvio de confirmação continuam enfileirando, sem entrega: devem ser
bloqueados pelo freeze geral quando a exigência for zero escritas.

## Qualificação necessária

Os testes de controlador usam arquivos reais em Linux. Os testes HTTP usam
TestServer, banco EF InMemory e remetente sintético, portanto não qualificam
PostgreSQL, a rede real ou o provedor. Exigir ensaio separado com banco conectado,
GETs autenticados, worker ativo e e-mail sintético, drain, restart/recriação e
baseline integral invariável. Qualificar o digest publicado exato e uma estratégia
separada de bootstrap e retorno ao BFF antigo, que não possui este controlador.
