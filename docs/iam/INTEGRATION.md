# Integração dos apps

O discovery em `{issuer}/.well-known/openid-configuration` é fonte de verdade. Não codifique endpoints/algoritmos fora do contrato; permita apenas RS256 e tipo access token na API. Use TLS, JWKS cache com atualização controlada, issuer e audience exatos, expiração e clock skew limitado. ID token nunca autoriza uma API.

- Android/Kotlin: AppAuth-Android com AuthorizationServiceConfiguration.fetchFromIssuer, AuthorizationRequest.Builder, response_type=code, PKCE S256, scope=openid offline_access lumiscore.profile.read; navegador do sistema, App Link HTTPS previamente verificado; preserve state/nonce, armazene AuthState criptografado por chave do Android Keystore, atualize uma única vez por vez, apague ao sair. Não utilize WebView.
- Godot: plugin OIDC nativo/auditado por plataforma, navegador do sistema e App/Universal Link, validar state/nonce; armazenamento no KeyStore/Keychain por bridge. Não implementar troca própria ou guardar refresh no user:// sem proteção.
- Web: ASP.NET Core AddOpenIdConnect com code+PKCE, cookie HttpOnly Secure; tokens no servidor e CSRF em mutações.
- .NET API: AddJwtBearer com Authority=https://<issuer>/; Audience=lumiscore; RequireHttpsMetadata=true; TokenValidationParameters.ValidTypes=["at+jwt"]; ValidAlgorithms=["RS256"]; ClockSkew=TimeSpan.FromSeconds(30). Exija scope específico e resource owner sub conhecido. A API não aceita papel de admin vindo de app de jogador.
- M2M: cliente confidencial provisionado pelo operador; POST endpoint token com grant_type=client_credentials e scope lumiscore.service.read; segredo em secret store. Cliente de serviço tem sub com prefixo service:, nunca player.
- OIDC logout encerra SSO no browser; revogue refresh via revocation. Revogação global fica disponível na área Segurança. APIs operam offline apenas com JWT previamente válido em ações permitidas; novos logins e refresh exigem IAM disponível.

Não existe migração automática Firebase: idempotência de mapeamento (issuer, subject) e vínculo histórico devem ser implementados e ensaiados antes do piloto. Nunca trocar ID token externo por qualquer audience. Não desativar Firebase dos jogos publicados.
