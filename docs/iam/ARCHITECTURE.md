# Arquitetura e threat model

Browser/jogo → HTTPS/OIDC → Heimdall.Host → PostgreSQL. APIs externas validam JWT com discovery e JWKS; LumisCore/Wallet têm bancos próprios. O realm desta prévia é de primeira parte. Clientes de terceiros e pairwise subject não foram habilitados. Um escopo não substitui autorização de recurso. Os modelos tenant/membership são base de evolução; nenhum tenant é aceito de input nem utilizado para autorizar recursos nesta prévia.

ADRs: monólito modular e único container; PostgreSQL durável; bibliotecas Identity/OpenIddict delegam protocolos; JWS access token curto, artefatos internos protegidos; nenhum password/implicit grant, secrets apenas configuração; domínio/issuer fixos; ambiente isolado; chaves diferentes para signing, encryption e Data Protection; provisionamento por comando offline; CI sem deploy automático.

## Threat model (STRIDE)
- Spoofing: signature, issuer, audience (consumidores), PKCE S256, consentimento, e-mail verificado, lockout, MFA admin. Risco: sessão de usuário roubada; cookie HttpOnly/Secure e expiração.
- Tampering: state/nonce são dever dos clientes; OpenIddict valida redirects e grant binding. Admin POST exige CSRF e confirmação de senha. Banco via TLS VerifyFull remoto.
- Repudiation: eventos append-only via EF; privilégios PostgreSQL devem impedir UPDATE/DELETE da tabela Audit; eventos e falhas não cobrem todo protocolo.
- Information disclosure: JWT sem senha/email/security stamp; PII minimizada; respostas genéricas; não habilitar log de corpo/cabeçalhos. Logs de infraestrutura não devem registrar query strings de confirmação.
- DoS: limites globais e por IP sensível em uma instância; lockout conta; medir efeitos antes da escala; in-memory não é coordenação entre réplicas.
- Elevation: role SecurityAdmin + amr=mfa, sem papel no token de jogador; usuários administrativos não são contas de jogo; operações sensíveis revalidam password. Ainda falta revisão independente, política de reautenticação temporal.

A autorização é criada por consentimento com seu próprio ID, permitindo delimitar família de refresh. TTL inicial 10 min/30 dias; sessão absoluta 90 dias; reuso tolerância zero. Comportamento concorrente e revogação de família devem ser testados. Revogar grant não invalida JWT local imediatamente. Para operações críticas, considerar introspection autenticada com client separado e permissões específicas após avaliação. A prévia não emite tokens para tenants terceiros.

O store de usuários protege valores de tokens Identity (inclusive chave TOTP e códigos de recuperação) via Data Protection com purpose isolado por usuário, provider e finalidade. Identity conserva a geração/validação/consumo, incluindo concorrência. Em ambiente remoto a key ring no PostgreSQL é protegida por certificado dedicado.
