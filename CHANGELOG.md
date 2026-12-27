# Changelog

## 1.1.0-preview.1 — 2026-12-27
- Novo host ASP.NET Core .NET 10, ASP.NET Identity, OIDC OpenIddict, PostgreSQL e portal Razor.
- Autorização code+PKCE, escopo de serviço, consentimento, refresh/revoke/logout, descoberta e JWKS.
- Segurança de conta, MFA TOTP, vinculação Google opcional, auditoria e console administrativo inicial.
- Docker, Render staging gratuito externo ao serviço legado, migrations, CI e QualityLab.
- Legado isolado em Heimdall.Legacy.slnx, nenhuma migração real ou corte de clientes.
- Remoção de material JWT privado e senha administrativa da configuração nova; histórico requer rotação e resposta a incidente.
