# Heimdall — IAM independente

**Estado:** prévia de homologação 1.1.0-preview.3. Não substitui o Firebase dos jogos publicados, não é release estável e não está aprovado para produção.

Heimdall concentra identidades, autenticação, SSO e autorização. LumisCore conserva perfis/jogos e Wallet mantém saldos/ledger. O novo host é um monólito ASP.NET Core 10 + Identity + OpenIddict + PostgreSQL. A implementação anterior continua versionada em `Heimdall.Legacy.slnx`, não incluída no container novo. Não há migração automática de usuários legados.

## Executar localmente

Requisitos: SDK .NET 10.0.405, Docker com Compose, OpenSSL e Python 3. O PostgreSQL local é descartável; não use o banco real durante os testes.

Linux/macOS (Bash):
```bash
cp .env.example .env
# Preencha POSTGRES_PASSWORD com valor aleatório. Para apenas rodar PostgreSQL:
docker compose up -d postgres
export ASPNETCORE_ENVIRONMENT=Development
export Iam__AllowDevelopmentKeys=true
export Iam__RegistrationEnabled=true
export Email__DevelopmentPickup=true
# Ajuste a senha para a mesma que configurou em .env.
export ConnectionStrings__Iam='Host=localhost;Database=heimdall;Username=heimdall;Password=<senha>;SSL Mode=Disable'
dotnet dev-certs https --trust
dotnet run --project src/Heimdall.Host -- --migrate
dotnet run --project src/Heimdall.Host -- --bootstrap
ASPNETCORE_URLS=https://localhost:7443 dotnet run --project src/Heimdall.Host --no-launch-profile
```

Windows PowerShell:
```powershell
Copy-Item .env.example .env
# Preencha POSTGRES_PASSWORD no .env e na conexão.
docker compose up -d postgres
$env:ASPNETCORE_ENVIRONMENT="Development"
$env:Iam__AllowDevelopmentKeys="true"
$env:Iam__RegistrationEnabled="true"
$env:Email__DevelopmentPickup="true"
$env:ConnectionStrings__Iam="Host=localhost;Database=heimdall;Username=heimdall;Password=<senha>;SSL Mode=Disable"
dotnet dev-certs https --trust
dotnet run --project src/Heimdall.Host -- --migrate
dotnet run --project src/Heimdall.Host -- --bootstrap
$env:ASPNETCORE_URLS="https://localhost:7443"
dotnet run --project src/Heimdall.Host --no-launch-profile
```

Para iniciar **host + PostgreSQL em Compose**, gere três certificados IAM com `scripts/generate-certs.sh`, preencha as variáveis em `.env` a partir dos PFX base64, e exporte o certificado HTTPS local em `deploy/local.pfx` (com senha LOCAL_CERT_PASSWORD e permissão de leitura exclusiva para o processo de desenvolvimento). Execute `docker compose run --rm heimdall --migrate`, `docker compose run --rm heimdall --bootstrap`, e `docker compose up -d`. A senha e os arquivos base64 são segredos. O diretório de pickup de e-mails no container é apenas para testes e contém tokens temporários.

O portal está em https://localhost:7443/ e a descoberta em https://localhost:7443/.well-known/openid-configuration. Abrir /admin exige papel SecurityAdmin e MFA. O administrador é provisionado **uma vez** com `Bootstrap__AdminEmail` e `Bootstrap__AdminPassword` no comando --bootstrap. Remova essas variáveis após execução. Não existe senha administrativa padrão. Configure seu autenticador no portal Segurança e entre novamente com MFA.

## Qualidade e implantação

```bash
# Banco descartável, conectado via ConnectionStrings__Iam, ambiente Development:
bash scripts/qualitylab.sh
```

- [Auditoria inicial e limitações](docs/iam/AUDIT.md)
- [Evidência de validação](docs/iam/VALIDATION.md)
- [Arquitetura e threat model](docs/iam/ARCHITECTURE.md)
- [Render + Neon](docs/iam/RENDER.md)
- [Integração OIDC](docs/iam/INTEGRATION.md)
- [Operação, migração e rollback](docs/iam/OPERATIONS.md)
- [Segurança](SECURITY.md)

Documentos e scripts históricos fora de docs/iam descrevem o legado. Não use seus exemplos de chaves, senhas ou deploy Vercel para o novo host.

## Estado dos gates
A CI usa um PostgreSQL descartável e executa a validação unitária, migração e smoke OIDC. O resultado deve ser conferido na execução específica; não pressupõe homologação real de Google/Firebase, Docker/Render, isolamento entre tenants, rotação ou recuperação. Nenhum serviço de produção é alterado pela CI.

### Cadastro federado com Firebase

Consulte [a configuração e os limites de segurança do Firebase](docs/iam/FIREBASE.md). O Heimdall permanece o emissor OIDC e o proprietário dos identificadores globais do ecossistema.
