# Protocolo externo e proxies confiáveis

O BFF usa `Request.IsHttps` ao emitir e excluir o cookie de renovação. Em uma
terminação HTTPS externa com tráfego HTTP interno, o proxy imediato deve enviar
o protocolo externo correto e o BFF deve confiar somente nesse proxy.

Configure `ReverseProxy__KnownProxies__0` com o IP literal canônico do Edge na
rede privada do BFF. É uma lista explícita, não uma rede inteira; há limite fixo
de um salto. Quando configurada, substitui as confianças locais padrão. Sem essa
configuração, os padrões de loopback do ASP.NET Core são mantidos. Valores vazios,
hostnames, CIDRs e endereços não canônicos impedem iniciar o middleware.

Não habilite `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`: o BFF recusa esse modo
global, que removeria as restrições de origem. Não publique a porta do BFF e
preserve Finance/Debt internos e seus bancos separados.

Para o ingresso dedicado exclusivamente ao túnel HTTPS, configure em **todos**
os reverse proxies ao BFF, tanto durante contenção quanto na configuração final:

```caddyfile
reverse_proxy bff:8080 {
    header_up X-Forwarded-Proto https
}
```

Esse valor deve substituir o cabeçalho enviado pelo cliente. O contrato exige
que esse ingresso seja alcançável apenas pelo túnel HTTPS e pelos administradores
da infraestrutura. Não use essa constante em uma rota que também aceite HTTP
público sem redirecionamento. Não reescreva `Set-Cookie` no Edge.

O endereço do Edge deve permanecer fixo na rede privada ou ser reconciliado,
verificado e atualizado pela operação em toda recriação suportada. Mudança de
IP não cadastrada deve impedir o aceite operacional. Backup/restauração e
reabertura devem preservar a confiança, a configuração do Caddy e a imagem
qualificada; não restaurar silenciosamente a configuração anterior.

Antes da liberação, provar na rota HTTPS pública: cookie `finance_control_refresh`
com Secure, HttpOnly, SameSite=Strict e Path=/api/v1/auth, renovação 200 e rotação.
Provar em isolamento que outro peer não consegue impor HTTPS por cabeçalho.
Preservar respostas privadas antes dos asserts; após resultado incerto de refresh,
inspecionar sessões antes de repetir, pois o token anterior é consumido. Não
repetir cadastro, envio ou confirmação já concluídos.
