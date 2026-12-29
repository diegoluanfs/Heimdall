# Firebase Authentication — homologação

O Firebase é o provedor de credenciais, não o emissor de tokens dos aplicativos. Heimdall continua responsável pelo UID global local (GUID), sessão, OIDC/PKCE, consentimento, escopos, permissões, MFA, auditoria e revogação dos seus próprios grants. Neon permanece o banco. Os projetos Firebase de aplicativos publicados não devem ser alterados.

## Projeto dedicado

1. Criar um projeto Firebase Spark separado, sem Analytics, Firestore, Hosting ou cobrança. Ativar Authentication por e-mail/senha; opcionalmente Google usando nome público e endereço de suporte aprovado.
2. Em Authentication > Settings, adicionar somente o hostname do Render de homologação à lista de domínios autorizados, além dos domínios padrão do Firebase. Exigir senha com 12–256 caracteres; esse mínimo vale também nos fluxos de recuperação. Não habilitar provedor anônimo, SMS ou acesso personalizado.
3. Registrar app Web e copiar somente o projectId, apiKey e appId da configuração pública do SDK. Não criar ou baixar conta de serviço nem transferir chaves privadas Firebase. A API key Web identifica o projeto, não autoriza acesso administrativo.
4. Configurar o serviço Render de homologação, sem substituir as variáveis existentes:

| Variável | Valor |
| --- | --- |
| Firebase__Enabled | true |
| Firebase__GoogleEnabled | true somente após habilitar Google no Firebase |
| Firebase__ProjectId | ID do projeto dedicado |
| Firebase__ApiKey | API key Web do projeto |
| Firebase__AppId | app ID Web do projeto |
| Iam__RegistrationEnabled | true |

Não adicione valores reais ao Git. Para voltar ao modo anterior, desative as duas opções Firebase e o cadastro; isso não migra credenciais ou contas criadas via Firebase.

## Fluxo de usuário

Cadastro: o usuário informa nome, e-mail e senha e aceita o aviso. O Firebase envia um link de verificação; apenas após confirmação, login e conclusão do cadastro Heimdall é criado o GUID no PostgreSQL. Google usa o SDK Web oficial, token recente e onboarding confirmado. O vínculo local é `(Firebase:<projectId>, uid)` em AspNetUserLogins; não há migração de esquema. O Heimdall não une usuários preexistentes por igualdade de e-mail. A política de vinculação dos provedores dentro do projeto Firebase é independente do vínculo local.

Recuperação de senha e confirmação são gerenciadas e entregues pelo Firebase. O link de continuação retorna a /account/login no domínio autorizado. Login local de administradores provisionados permanece separado, protegido por MFA; não existe recuperação pública de administrador através do Firebase.

## Segurança e limites

- REST exclusivamente em endpoints fixos oficiais via TLS, sem registrar credenciais e sem redirecionamentos. JWT RS256 verificado com chaves públicas Google, com cache temporário, audiência e emissor exatos, exp/iat/auth_time e UID. A autenticação deve ser recente (5 minutos) e a consulta de conta deve confirmar UID, e-mail, estado e verificação.
- Cadastro pendente usa cookie criptografado HttpOnly, Secure, SameSite Strict e duração de 5 minutos. CSRF obrigatório. Senhas do Firebase não são persistidas pelo Heimdall.
- Operações de perfil, MFA e revogação exigem reautenticação; Google pode emitir uma confirmação local de 5 minutos, associada ao UID local e security stamp.
- Refresh de grants federados é limitado a 8 horas desde a sessão local de origem. Firebase não propaga revogação imediata a tokens e sessões já emitidos pelo Heimdall. Bloqueio local/revogação local continuam necessários; sincronização de revogação Firebase e exclusão integral da conta externa são itens futuros de produção.
- O cadastro está sujeito às quotas gratuitas de e-mail, criação de contas e requisições do Firebase. Não há cobrança configurada. Monitorar quotas antes de produção. Nunca testar contra os projetos dos jogos publicados.
- Migração de usuários existentes exige estratégia e autorização específicas; não converter uma identidade administrativa em conta de jogador.

## Homologação

Executar QualityLab (unitários com JWK RSA e REST simulados, regressão OIDC/DB e Docker). Além dos testes automatizados, realizar com conta autorizada: cadastro e recebimento do e-mail, confirmação, login, conclusão do perfil, login Google e confirmação de mesma identidade quando aplicável, recuperação, MFA e logout/revogação. Verificar UID em AspNetUserLogins e ausência de senha local para usuários Firebase. Não declarar homologação real antes desses ensaios.
