# Segurança

Não publique informações sobre vulnerabilidades ou credenciais em issues públicas. Use comunicação privada com o mantenedor. Não execute testes contra usuários/dados reais sem autorização. O histórico contém material JWT privado legado; trate-o como comprometido e substitua-o em todos os ambientes. A branch nova remove chaves e senha padrão da configuração ativa, mas não altera histórico nem serviços remotos.

Atuais limites de segurança e deployment constam de docs/iam/AUDIT.md, ARCHITECTURE.md e OPERATIONS.md. A prévia não está aprovada para produção. Não habilite Debug, logs de payload, secrets, chaves efêmeras ou conexão PostgreSQL sem VerifyFull em Staging/Production.
