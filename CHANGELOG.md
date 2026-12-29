# Changelog

## 1.1.0-preview.2 — 2026-12-29
- Nova marca Heimdall, emblema próprio WebP, portal responsivo e cadastro visível com estado de disponibilidade.
- Cadastro com nome, confirmação de senha e aceite do aviso de homologação, protegido por CSRF e unicidade de e-mail.
- Resend por HTTPS, confirmação e recuperação; SMTP legado e pickup local continuam disponíveis.
- Onboarding Google com verificação explícita e sem associação automática por e-mail; contas de domínio externo exigem confirmação independente.
- Perfil editável com reautenticação; testes ampliados; sem migração de banco necessária.

## 1.1.0-preview.1 — 2026-12-27
- Novo host ASP.NET Core .NET 10, ASP.NET Identity, OIDC OpenIddict, PostgreSQL e portal Razor.
- Autorização code+PKCE, escopo de serviço, consentimento, refresh/revoke/logout, descoberta e JWKS.
- Segurança de conta, MFA TOTP, vinculação Google opcional, auditoria e console administrativo inicial.
- Docker, Render staging gratuito externo ao serviço legado, migrations, CI e QualityLab.
- Legado isolado em Heimdall.Legacy.slnx, nenhuma migração real ou corte de clientes.
- Remoção de material JWT privado e senha administrativa da configuração nova; histórico requer rotação e resposta a incidente.
