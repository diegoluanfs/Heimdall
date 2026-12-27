# Auditoria e decisões — 2026-12-27
Base: main 56b684893be81527b7f79075ceb403e1fb8fb523. Branch adicional feature/postgresql-persistence preservada; não mesclada. Não havia testes versionados, nem tags de release verificadas no clone. O histórico contém chave JWT privada, senha administrativa padrão e arquivos sensíveis também na branch PostgreSQL. **Considere o material comprometido; revogue/rotacione antes de usar qualquer serviço antigo.** Não republicamos seus valores nem reescrevemos histórico. Faça auditoria de todas as branches e credenciais externamente. Em especial, não confie em JWT antigos potencialmente forjáveis.

Problemas do legado: autenticação direta por senha sem fluxo OIDC, emissão própria, autorização administrativa baseada em papel da audiência do cliente, refresh não atomicamente rotacionado, configuração de SQLite e container que excluía o projeto Web, deployment automático de Vercel/Render. O legado foi preservado em solução distinta; removemos configuração PEM do estado atual da branch e fallback de senha padrão, mas não o homologamos. Nenhum contrato legado foi migrado automaticamente. O container e CI novos não executam os endpoints antigos. Isso é uma mudança de contrato para o ambiente de homologação, não para produção.

## Escopo da prévia
| Área | Implementado | Limitações |
|---|---|---|
| Identity | UUID, e-mail verificado, senha Identity, registro, recuperação, lockout, TOTP | SMTP real e segurança de recuperação a homologar; proteção contra enumeração temporal incompleta |
| OIDC | OpenIddict discovery/JWKS, PKCE S256, token, userinfo, revoke, end-session, client credentials | prompt=login/max_age falham fechado; consentimento por autorização; sem SDK oficial neste ramo |
| Persistência | EF migration PostgreSQL, Identity, aplicações, grants, tokens, Data Protection, auditoria | migração de usuários legados não executada; backup/restore e chaves em rotação não ensaiados |
| Autorização | escopos separados, M2M distinto, admin SecurityAdmin + MFA; modelos tenant/membership | políticas granularizadas e isolamento tenant de APIs de recurso não entregues; sem emissão de claims tenant |
| Federação | Google opt-in com vinculação comprovada pelo password e callback XSRF, sem mescla automática | Firebase e piloto ColorRush pendentes; Google real precisa homologação |
| Console | portal responsivo, segurança, revogar sessões individuais ou todas, métricas e consultas administrativas, bloquear/desbloquear via API | CRUD clientes, memberships, roles granulares e administração completa pendentes |
| Deploy | Dockerfile, Compose, Render Blueprint sem segredos, CI, QualityLab | Render/Neon dependem das contas e configurações; não afirmamos conexão até prova |
