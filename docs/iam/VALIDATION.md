# Evidência de QA — 27/12/2026

Execução local real no executor Linux x64; .NET SDK 10.0.405, runtime 10.0.16, PostgreSQL 16.2 descartável (porta local isolada). O QualityLab utilizou e-mails locais de teste, usuários/segredos gerados sinteticamente e um certificado HTTPS temporário verificado pelo cliente. Chaves OIDC/Data Protection de desenvolvimento usadas **somente** no ambiente de teste; a aplicação remota exige certificados persistentes. O rate limit por IP foi aumentado exclusivamente em Development com Iam:ProtocolTestMode para executar a bateria compacta; não representa teste de abuso ou de carga.

| Etapa | Resultado | Duração |
|---|---|---:|
| Restore | PASS | 2 s |
| Build Release | PASS, 0 avisos, 0 erros | 7 s |
| Unit | PASS, 9/9, 0 skipped | 2 s |
| Dependências transitivas | PASS, nenhum pacote vulnerável no host segundo fontes NuGet consultadas | 4 s |
| PostgreSQL migration | PASS | 2 s |
| HTTPS OIDC E2E | PASS, 45 verificações | 11 s |

A primeira consulta EF à tabela de histórico em um banco vazio informa que a tabela ainda não existe; a migração concluiu e /health/ready retornou 200. O warning de Data Protection em Development é esperado neste perfil descartável. Não é permitido em ambiente remoto.

E2E confirmado: discovery, issuer canônico, JWKS, ausência de password/implicit grant, PostgreSQL ready; cadastro, e-mail de teste, confirmação, login, CSRF, consentimento, redirect, state, nonce, PKCE S256, audiência, userinfo, rejeição de ID token e assinatura adulterada, uso único de code, refresh rotativo e revogação da família por replay, endpoint de revoke, redirects não autorizados e PKCE plain rejeitados; M2M com identidade distinta, recuperação de senha, administrador sem MFA negado, enrollment TOTP, verificação e acesso administrativo com MFA.

Correção durante QA: a criação da chave TOTP altera o security stamp; foi necessário renovar o cookie autenticado antes de aceitar a verificação do código. A execução final confirmou o fluxo corrigido.

Não executados: Docker build/Compose (engine indisponível no executor), deploy Render/Neon, SMTP/Google real, Firebase, integração de apps, carga e concorrência extensa, backup/restauração e rotação de chaves remota, revisão independente e isolamento tenant de recursos. Não declare production-ready. Consulte AUDIT.md para a relação de funcionalidades pendentes.
