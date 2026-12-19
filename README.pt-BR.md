# Finance Control - BFF

[English](README.md) | **Português (Brasil)**

[![CI](https://github.com/Matheus22003/finance-control-bff/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Matheus22003/finance-control-bff/actions/workflows/ci.yml)

Backend for Frontend responsável pela autenticação, segurança, fachadas CRUD e agregação dos serviços Finance e Debt. Tanto o frontend web Angular quanto o app mobile Expo acessam somente este serviço.

## Posição na arquitetura

O BFF é a única API pública consumida pelo frontend web e pelo app mobile. Ele
valida a sessão, aplica autorização, agrega os domínios e encaminha chamadas
internas para Finance Service e Debt Service. Clientes nunca acessam os
microserviços diretamente.

### Mapa do projeto

| Repositório | Papel |
|---|---|
| [`finance-control-frontend`](https://github.com/Matheus22003/finance-control-frontend) | Cliente web Angular |
| [`finance-control-mobile`](https://github.com/Matheus22003/finance-control-mobile) | Cliente nativo Expo |
| `finance-control-bff` | API pública e gateway |
| [`finance-control-finance-service`](https://github.com/Matheus22003/finance-control-finance-service) | Receitas, despesas e planejamento |
| [`finance-control-debt-service`](https://github.com/Matheus22003/finance-control-debt-service) | Pessoas, amizades, grupos e dívidas |
| [`finance-control-infra`](https://github.com/Matheus22003/finance-control-infra) | Ambiente integrado e deploy |
| [`finance-control-docs`](https://github.com/Matheus22003/finance-control-docs) | Contratos e operação |

Contratos públicos versionados ficam em `openapi/openapi-v1.json`; mudanças de
contrato devem ser avaliadas junto dos clientes e dos dois serviços de domínio.

```mermaid
flowchart LR
    Web[Frontend web] -->|HTTPS /api/v1| BFF[BFF: autenticação e API pública]
    Mobile[App mobile] -->|HTTPS /api/v1| BFF
    BFF -->|HTTP interno| Finance[Finance Service]
    BFF -->|HTTP interno| Debt[Debt Service]
    BFF --> BffDb[(Banco exclusivo do BFF)]
    Finance --> FinanceDb[(Banco exclusivo do Finance)]
    Debt --> DebtDb[(Banco exclusivo do Debt)]
```

Os três bancos usam PostgreSQL. Cada serviço acessa somente o próprio banco.
O BFF deriva `X-Finance-Control-User-Id` do usuário autenticado nas chamadas
internas; esse header não substitui autenticação na fronteira pública.

### Estado operacional atual (18/12/2026)

Na topologia atual de produção a custo zero, BFF, Finance Service e Debt Service rodam no ZimaOS com três bancos PostgreSQL `17` locais e isolados (`17.12`: `fc_bff`, `fc_finance` e `fc_debt`, sem porta `5432` exposta no host). O Neon permanece intacto apenas como reserva e não é o banco primário ativo. O cliente web está publicado na Vercel (`Vercel -> zrok -> Caddy no ZimaOS -> BFF`). O APK Android interno `1.0.1` (`versionCode 6`, perfil preview do EAS) foi validado fisicamente em Android em 18/12/2026 cobrindo fluxos autenticados, entrega de Expo Push (`/finance` e `/debts` sem replay) e rotação forçada de token expirado; iOS/APNs e distribuição em loja seguem pendentes.

## Stack

- .NET `10` (SDK `10.0.405` em [global.json](global.json), runtime ASP.NET Core `10.0.16` no [Dockerfile](Dockerfile))
- Minimal APIs
- JWT Bearer
- Typed `HttpClient`
- SignalR autenticado por JWT (notificações web)
- Web Push (`WebPush` `1.0.13`) e sender Expo Push opcional (`MobilePush__Enabled`, padrão `false`)
- OpenAPI nativo 3.1
- Scalar e Swagger UI
- ProblemDetails (RFC 7807)
- SMTP local (Mailpit) e API HTTPS do Brevo com outbox persistente de confirmação (`auth_email_outbox`)

## Endpoints públicos

| Método | Caminho | Descrição |
|---|---|---|
| `GET` | `/health` | Estado da aplicação |
| `POST` | `/api/v1/auth/register` | Retorna `202` e enfileira a confirmação de e-mail em `auth_email_outbox` sem revelar contas existentes |
| `POST` | `/api/v1/auth/login` | Autentica e cria uma sessão por dispositivo |
| `POST` | `/api/v1/auth/refresh` | Rotaciona o refresh token em cookie HttpOnly |
| `POST` | `/api/v1/auth/confirm-email` | Confirma o e-mail usando um token temporário |
| `POST` | `/api/v1/auth/resend-confirmation` | Enfileira o reenvio da confirmação em `auth_email_outbox` sem revelar contas existentes |
| `POST` | `/api/v1/auth/forgot-password` | Envia o link de recuperação com resposta neutra |
| `POST` | `/api/v1/auth/reset-password` | Redefine a senha e revoga todas as sessões |
| `POST` | `/api/v1/auth/confirm-email-change` | Confirma a troca de e-mail |
| `POST` | `/api/v1/auth/mobile/login` | Autentica o app mobile e cria sessão por instalação |
| `POST` | `/api/v1/auth/mobile/refresh` | Rotaciona o refresh token mobile enviado no corpo |
| `POST` | `/api/v1/auth/mobile/logout` | Revoga a sessão identificada pelo refresh token mobile |

Essas rotas dispensam JWT, mas validam as credenciais ou tokens do respectivo
fluxo. As rotas de negócio exigem JWT Bearer. Web usa refresh token em cookie
HttpOnly; mobile usa refresh token opaco no corpo, vinculado à instalação.

## Endpoints protegidos

| Grupo | Caminhos |
|---|---|
| Dashboard | `GET /api/v1/dashboard` |
| Finance | Resumo, tendência, projeção de caixa, metas com aportes manuais ou vinculados ao saldo disponível de receitas, detalhamento da distribuição de cada receita, categorias padrão e personalizadas, filtros, CRUD de receitas/despesas, conversão atômica entre receita e despesa (`POST /api/v1/finance/transactions/{id}/conversion`), recorrências e orçamento mensal em `/api/v1/finance` |
| Pessoas | CRUD em `/api/v1/people` |
| Dívidas | Resumo, CRUD, pagamentos, histórico e registro/confirmação do plano simplificado em `/api/v1/debts` |
| Notificações | Caixa persistente, preferências por evento/canal, inscrições Web Push, dispositivos push mobile, sincronização, leitura e contagem em `/api/v1/notifications`; hub em `/api/v1/notifications/hub` |
| Segurança | Logout web em `POST /api/v1/auth/logout`, troca de senha em `POST /api/v1/auth/change-password` e gestão em `/api/v1/auth/sessions` |
| Social | Amizades em `/api/v1/friends` e grupos em `/api/v1/groups` |
| Relatórios | Histórico e CSV em `/api/v1/reports` |
| IA | Análise em `POST /api/v1/ai/analyze` e perguntas em `POST /api/v1/ai/ask` |

Na área de conta, `/api/v1/users/me` oferece perfil, preferências, avatar, troca de e-mail, exportação, elegibilidade para exclusão (`/api/v1/users/me/deletion-eligibility`) e exclusão. A busca de usuários fica em `GET /api/v1/users/search`.

A exclusão exige senha e a confirmação literal `EXCLUIR`. O BFF consulta pendências no Debt Service, remove dados privados nos serviços de domínio e apaga a identidade por último. Dívidas abertas, pagamentos pendentes, planos simplificados ativos e grupos administrados bloqueiam a operação.

Consulte os exemplos em [FinanceControl.Bff.http](src/FinanceControl.Bff/FinanceControl.Bff.http), o [contrato OpenAPI versionado](openapi/openapi-v1.json) e os [endpoints](src/FinanceControl.Bff/Endpoints) para os detalhes dos payloads e respostas.

Em `Development`, a especificação `/openapi/v1.json`, o Scalar em `/scalar/v1` e o Swagger UI em `/swagger` também exigem JWT. Fora de Development/Testing, a especificação runtime não é mapeada; as interfaces visuais existem apenas em Development. Logout web, troca de senha e gestão de sessões exigem JWT.

## Notificações em tempo real

O BFF persiste notificações direcionadas aos usuários envolvidos em amizades, grupos, dívidas, pagamentos e liquidações simplificadas. Alterações de despesa ou orçamento geram alertas ao cruzar 80% ou 100% do limite mensal da categoria. Metas geram alertas quando são concluídas, ficam a até 30 dias do prazo ou vencem sem atingir o valor esperado. Depois da persistência, o hub SignalR envia `notificationReceived` apenas às conexões autenticadas daquele usuário.

`POST /api/v1/notifications/sync` reavalia orçamento e metas no estado atual. Cada regra usa uma chave persistente de deduplicação, portanto abrir o site, reconectar o SignalR ou colocar o aplicativo em primeiro plano não repete um alerta já emitido para o mesmo evento.

O evento em tempo real é um aviso de mudança; os clientes sempre consultam novamente os endpoints REST protegidos para obter o estado oficial. A estratégia de entrega varia por cliente:

- **Web**: usa SignalR em `/api/v1/notifications/hub`. Atrás dos rewrites da Vercel em `*.vercel.app`, o cliente web usa **Long Polling**; o BFF configura `LongPolling.PollTimeout` para 25 segundos em `Program.cs` para encerrar polls ociosos antes do limite de 60 segundos do proxy público. O token do hub é aceito pela query string somente no caminho restrito `/api/v1/notifications/hub`, conforme a limitação dos transportes WebSocket/SSE no navegador.
- **Mobile**: deliberadamente **não** mantém cliente SignalR. Ele utiliza **Expo Push** como aviso de mudança combinado com **revalidação REST** autenticada (ao focar, retornar de segundo plano e receber push) e `POST /api/v1/notifications/sync`.

Cada um dos 24 tipos de evento possui preferências independentes para caixa do
aplicativo, Web Push e e-mail. A caixa começa habilitada, Push respeita também o
interruptor global da conta e e-mail granular começa desabilitado para evitar
mensagens inesperadas. As preferências ficam em
`notification_preferences`; as inscrições de navegador ficam em
`push_subscriptions`, sempre vinculadas ao usuário autenticado.

Os endpoints protegidos `GET/PUT /api/v1/notifications/preferences` gerenciam a
matriz de canais. `GET/POST/DELETE /api/v1/notifications/push/subscriptions`
gerenciam dispositivos sem devolver endpoint ou chaves privadas ao cliente. O
BFF usa `WebPush` `1.0.13` e remove automaticamente inscrições expiradas quando
o provedor responde `404` ou `410`.

Para ativar Web Push em produção, configure um único par VAPID por ambiente:

```text
WebPush__Enabled=true
WebPush__Subject=mailto:owner@example.org
WebPush__PublicKey=sua-chave-publica-vapid
WebPush__PrivateKey=sua-chave-privada-vapid
```

Somente a chave pública é entregue ao cliente. A chave privada permanece no
BFF e não deve ser registrada no Git.

O mobile possui registro próprio em `GET/POST /api/v1/notifications/mobile-devices`,
remoção em `DELETE /api/v1/notifications/mobile-devices/{installationId}/{platform}`
e teste autenticado em `POST /api/v1/notifications/mobile-devices/test`. O sender
Expo é controlado por `MobilePush__Enabled` (`false` por padrão em
[appsettings.json](src/FinanceControl.Bff/appsettings.json)); habilitá-lo exige
`MobilePush__ExpoApiUrl` em HTTPS e timeout entre 1 e 60 segundos. Quando
habilitado no ambiente publicado, a entrega de Expo Push foi validada fisicamente
em Android com o APK interno `1.0.1` (`versionCode 6`) em 18/12/2026 (rotas
`/finance` e `/debts` sem replay); iOS/APNs e distribuição em loja seguem
pendentes. Consulte [docs/mobile-push.md](docs/mobile-push.md), que documenta a
fronteira inicial de registro e revogação (o sender Expo foi adicionado atrás de
`MobilePush__Enabled`).

## Observabilidade

Cada requisição recebe um UUID no header `X-Correlation-ID`. O BFF preserva um
valor válido enviado pelo cliente ou gera um novo, devolve-o na resposta e o
propaga ao Finance Service e ao Debt Service. Os logs são emitidos em JSON com o
ID de correlação, método, caminho, status HTTP e duração. Respostas ProblemDetails
incluem `correlationId` e `traceId`, permitindo relacionar o erro aos três serviços
sem registrar tokens, payloads ou parâmetros sensíveis.

## Integrações com Finance e Debt

### Análise financeira e de dívidas

`POST /api/v1/ai/analyze` é protegido por JWT e limitado a cinco solicitações por usuário a cada cinco minutos fora do ambiente de testes. O body aceita `month` no formato `yyyy-MM`.

`POST /api/v1/ai/ask` recebe uma pergunta de 3 a 500 caracteres sobre receitas, despesas e dívidas. O chat não é persistido e cada pergunta é respondida de forma independente com o estado atual dos serviços. A rota permite até 15 perguntas por usuário a cada cinco minutos fora dos testes.

O BFF combina o resumo mensal do Finance Service com o contexto analítico calculado pelo Debt Service. Antes de chamar o provedor, remove identificadores, nomes, e-mails e descrições; grupos são enviados apenas como `Grupo 1`, `Grupo 2` ou `Sem grupo`.

A interface `IAiAnalysisProvider` possui duas implementações:

- `Mock`: padrão local, determinístico e sem chave;
- `OpenAiCompatible`: usa `POST /chat/completions` e funciona com Groq, OpenRouter e outros provedores compatíveis.

Nenhum SDK de fornecedor é necessário. Para usar o free tier do Groq:

```text
Ai__Provider=OpenAiCompatible
Ai__BaseUrl=https://api.groq.com/openai/v1/
Ai__ApiKey=sua-chave
Ai__Model=openai/gpt-oss-20b
Ai__TimeoutSeconds=30
Ai__MaxOutputTokens=800
Ai__UseJsonResponseFormat=false
```

Para experimentar o roteador gratuito do OpenRouter, altere somente:

```text
Ai__BaseUrl=https://openrouter.ai/api/v1/
Ai__Model=openrouter/free
Ai__ApplicationUrl=http://localhost:4200
Ai__ApplicationName=Finance Control
```

O provedor externo recebe apenas agregados sanitizados. Nas perguntas detalhadas, pessoas, grupos, dívidas e descrições de lançamentos são convertidos em aliases estáveis para aquela requisição. O BFF restaura os nomes somente depois de receber a resposta, sem expor o mapa de aliases ao provedor externo. As métricas mostradas no resultado continuam vindo dos cálculos determinísticos dos serviços, nunca do texto gerado pelo modelo. Respostas inválidas retornam ProblemDetails `502`, indisponibilidade ou limite externo retornam `503`, e timeout retorna `504`.

Perguntas factuais sobre quem deve, origem dos valores a pagar, totais de despesas, uso do orçamento e viabilidade das metas são respondidas deterministicamente pelo BFF. O contexto sanitizado da IA inclui limites por categoria, tendência, metas com aliases e projeção dos próximos seis meses. O modelo é usado somente nas perguntas abertas e explicações, evitando inversões entre credor e devedor, tratar projeções como garantias ou inventar valores.

O BFF é a única API consumida pelos clientes web e mobile. Internamente, ele chama:

- Finance Service em `/api/v1/finance/*` e `/api/v1/internal/*`;
- Debt Service em `/api/v1/people/*`, `/api/v1/debts/*`, `/api/v1/friends/*`, `/api/v1/groups/*` e `/api/v1/internal/*`.

O dashboard consulta em paralelo resumo, tendência, orçamento, metas e projeção do Finance Service e o resumo do Debt Service. As demais rotas funcionam como fachadas tipadas e devolvem contratos próprios do BFF.

Em desenvolvimento, o BFF espera o Finance Service em `http://localhost:8081` e o Debt Service em `http://localhost:8082`.

| Variável | Obrigatória | Padrão em Development |
|---|---|---|
| `FinanceService__BaseUrl` | Sim | `http://localhost:8081` |
| `FinanceService__TimeoutSeconds` | Não | `5` |
| `DebtService__BaseUrl` | Sim | `http://localhost:8082` |
| `DebtService__TimeoutSeconds` | Não | `5` |

Falhas de integração são devolvidas pelo BFF como ProblemDetails:

- `400`, `404`, `409` ou `422`: rejeição de negócio preservada do serviço;
- `502`: resposta inválida de um serviço;
- `503`: serviço indisponível;
- `504`: timeout na chamada de um serviço.

## Execução local

Execute os comandos PowerShell na raiz deste repositório. Requer o SDK
`10.0.405` indicado em [global.json](global.json) (`latestPatch`), um PostgreSQL
exclusivo do BFF já criado e acessível e, para operações integradas, Finance
na porta `8081` e Debt na porta `8082`. Os fluxos de e-mail locais esperam SMTP
em `localhost:1025`, por exemplo Mailpit.

```powershell
dotnet restore FinanceControl.Bff.sln --locked-mode
dotnet run --project src/FinanceControl.Bff/FinanceControl.Bff.csproj --launch-profile http
```

O perfil `http` seleciona Development e escuta em `http://localhost:5111`.
O [appsettings.Development.json](src/FinanceControl.Bff/appsettings.Development.json)
aponta para `finance_control_bff` em `localhost:5432`, usuário/senha locais
`finance_control`. Para outro banco, defina `ConnectionStrings__BffDatabase`.
O [inicializador](src/FinanceControl.Bff/Persistence/BffDatabaseInitializer.cs)
aplica as migrations EF Core no startup e cria contas demo persistidas, se ausentes.
Use somente banco local descartável para desenvolvimento.

Credenciais da conta demo de desenvolvimento:

```text
email: demo@financecontrol.local
password: ChangeMe123!
```

Fora de Development, configure `ConnectionStrings__BffDatabase`, `Jwt__Key`
(pelo menos 32 bytes), `DemoUser__Email`, `DemoUser__Password`,
`FinanceService__BaseUrl`, `DebtService__BaseUrl` e `Cors__AllowedOrigin` conforme
o ambiente. Consulte todos os padrões em [appsettings.json](src/FinanceControl.Bff/appsettings.json).
Guarde credenciais em variáveis de ambiente ou armazenamento de segredos.

### Entrega de e-mail, outbox e controle de despacho

O desenvolvimento usa SMTP e Mailpit. Staging e produção podem selecionar Brevo
sem trocar a interface utilizada pelos endpoints:

```text
Email__Provider=Brevo
Email__ApiBaseUrl=https://api.brevo.com/v3/
Email__ApiKey=sua-chave-brevo
Email__FromAddress=remetente-validado@example.com
Email__FromName=Finance Control
Email__FrontendBaseUrl=https://your-frontend.example
```

A chave é enviada somente no header `api-key` da requisição server-to-server.
Ela nunca é devolvida ao frontend ou registrada em logs.

O cadastro e o reenvio de confirmação gravam os envios de forma transacional na
tabela `auth_email_outbox`. O `ConfirmationEmailOutboxWorker` (controlado no
startup por `EmailOutboxWorker:Enabled`) assume itens com lease, aplica retry com
backoff em falhas transitórias e oferece semântica de entrega **at-least-once**
(não exactly-once).

Pausa e drenagem persistentes em modo fail-closed são controladas por
`EmailDispatch:ControlPath` (padrão `/run/finance-control-email/control.json`,
montado como diretório somente leitura) e `EmailDispatch:JournalPath` (padrão
`/var/lib/finance-control-email`). O status fica disponível somente para peers de
socket loopback em `GET /internal/operations/email-dispatch` e nunca deve ser
exposto no proxy público ou no OpenAPI. Consulte
[docs/email-dispatch-control.md](docs/email-dispatch-control.md) para o contrato
operacional completo.

As chaves ASP.NET Core Data Protection são persistidas no mesmo PostgreSQL
exclusivo do BFF. Reiniciar ou recriar o container não invalida links de
confirmação, recuperação ou troca de e-mail ainda dentro do prazo.

### Proxy HTTPS confiável e cookies

O BFF define o atributo `Secure` no cookie `finance_control_refresh` (`HttpOnly`,
`SameSite=Strict`, `Path=/api/v1/auth`) com base em `Request.IsHttps`. Atrás de um
proxy de borda com terminação HTTPS (como Caddy no ZimaOS encaminhando
`X-Forwarded-Proto: https`), configure `ReverseProxy__KnownProxies__0` com o IP
literal canônico explícito do proxy imediato na rede privada (`ForwardLimit = 1`).

Sem `ReverseProxy:KnownProxies`, valem os padrões de loopback do ASP.NET Core.
`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, entradas vazias, hostnames, CIDRs e
endereços IP não canônicos falham fechado na inicialização em
[ReverseProxyConfiguration.cs](src/FinanceControl.Bff/Auth/ReverseProxyConfiguration.cs).
Consulte [docs/reverse-proxy.md](docs/reverse-proxy.md) para o contrato completo.

## Testes

A [factory de testes](tests/FinanceControl.Bff.Tests/BffApplicationFactory.cs)
substitui PostgreSQL por EF InMemory, ignora a inicialização relacional e usa
clientes de domínio e sender de e-mail falsos. A suíte verifica comportamento
HTTP e regras nessas condições; não valida migrations PostgreSQL, constraints
relacionais, serviços reais ou entrega externa. A produção roda em PostgreSQL `17`
real no ZimaOS (Neon preservado apenas como reserva, custo zero). O health `/health`
não tem checagens de banco ou dependências registradas em `Program.cs`.

```powershell
dotnet restore FinanceControl.Bff.sln --locked-mode
dotnet test FinanceControl.Bff.sln --configuration Release --no-restore
```

## Integração contínua

O workflow [ci.yml](.github/workflows/ci.yml) é executado em pushes e pull requests para
`main` e `develop`, além de permitir execução manual. A pipeline restaura as
dependências pelo lock file, executa os testes em `Release` e valida a imagem
Docker do BFF. Também valida o snapshot OpenAPI com oasdiff e, nos PRs cuja base
possui contrato, bloqueia breaking changes classificadas como erro.

O workflow [publish-image.yml](.github/workflows/publish-image.yml) publica
`ghcr.io/matheus22003/finance-control-bff` para `linux/amd64` e `linux/arm64`,
com SBOM e proveniência, em pushes para `main`/`develop`, tags `v*` ou execução manual.
`main` e `develop` recebem a tag da branch e `sha-<12 primeiros caracteres>`;
tags `v*` perdem o prefixo `v`; execução manual em outra branch usa `manual-<12 caracteres>`.
O CI e a publicação são workflows separados; a publicação não espera o resultado
do workflow de CI. Não há filtro por caminho: um merge só de README em `main`
também pode publicar uma imagem. Um consumidor com atualização automática pode
implantá-la; publicação, implantação e migração de banco são operações distintas.

## Docker

Com PostgreSQL, Finance e Debt acessíveis a partir do container, o exemplo abaixo
usa Docker Desktop e as portas locais `5432`, `8081` e `8082`. Prepare o banco
e substitua os placeholders antes de executar:

```powershell
docker build --tag finance-control-bff:local .
docker run --rm --publish 8080:8080 `
  --env ConnectionStrings__BffDatabase="Host=host.docker.internal;Port=5432;Database=finance_control_bff;Username=finance_control;Password=replace-this-password" `
  --env Jwt__Key="replace-with-a-secret-key-containing-at-least-32-bytes" `
  --env DemoUser__Email="demo@example.com" `
  --env DemoUser__Password="replace-this-password" `
  --env FinanceService__BaseUrl="http://host.docker.internal:8081" `
  --env DebtService__BaseUrl="http://host.docker.internal:8082" `
  --env Email__Host="host.docker.internal" `
  finance-control-bff:local
```

O container escuta em `http://localhost:8080`. A terminação TLS deve ser feita pelo
proxy de entrada, que encaminha `X-Forwarded-Proto`; atrás de proxy em rede privada,
configure `ReverseProxy__KnownProxies__0` conforme
[docs/reverse-proxy.md](docs/reverse-proxy.md).

## Fontes de versão e contribuição

As versões exatas estão em [global.json](global.json), no
[projeto da aplicação](src/FinanceControl.Bff/FinanceControl.Bff.csproj),
no [projeto de testes](tests/FinanceControl.Bff.Tests/FinanceControl.Bff.Tests.csproj),
nos respectivos `packages.lock.json` e no [Dockerfile](Dockerfile).
Use PRs para mudanças e execute os checks acima. Alterações públicas devem manter
o snapshot OpenAPI e os clientes compatíveis. Mantenha `README.md` (inglês) e
`README.pt-BR.md` sincronizados, incluindo comandos, links e diagramas; os dois
idiomas devem ser revisados antes do merge.
